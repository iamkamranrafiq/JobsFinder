using System.Net;
using System.Net.Sockets;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace JobsFinder.IntegrationTests.QA.JF28;

/// <summary>
/// A throw-away database on the SAME Testcontainers server the ApiFactory started (no second container), so a QA test
/// can control every row a worker will see. Dropped on dispose.
/// </summary>
internal sealed class ScratchDatabase : IAsyncDisposable
{
    private readonly string _adminConnection;
    private readonly string _name;

    private ScratchDatabase(string adminConnection, string name, string connection)
    {
        _adminConnection = adminConnection;
        _name = name;
        ConnectionString = connection;
    }

    public string ConnectionString { get; }

    public static async Task<ScratchDatabase> CreateAsync(ApiFactory factory, bool migrate = true)
    {
        var admin = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("JobsFinder")!;
        var name = "qa28_" + Guid.NewGuid().ToString("N");
        await using (var conn = new NpgsqlConnection(admin))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        var scratch = new NpgsqlConnectionStringBuilder(admin) { Database = name, Pooling = false }.ConnectionString;
        var db = new ScratchDatabase(admin, name, scratch);
        if (migrate)
        {
            await using var ctx = db.Db(null);
            await ctx.Database.MigrateAsync();
        }

        return db;
    }

    public AppDbContext Db(Guid? tenantId, string? connection = null) => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection ?? ConnectionString).Options,
        new FixedTenantContext(tenantId));

    public async Task ExecuteAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var value = await cmd.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var conn = new NpgsqlConnection(_adminConnection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }
}

/// <summary>A TCP forwarder with latency that can be cut and brought back, to simulate a database outage.</summary>
internal sealed class OutageProxy : IAsyncDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly TimeSpan _latency;
    private readonly List<TcpClient> _sockets = [];
    private TcpListener? _listener;
    private CancellationTokenSource _cts = new();

    public OutageProxy(string host, int port, TimeSpan latency)
    {
        _host = host;
        _port = port;
        _latency = latency;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        ProxyPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
    }

    public int ProxyPort { get; }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Loopback, ProxyPort);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
        var token = _cts.Token;
        var listener = _listener;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(token);
                }
                catch
                {
                    return;
                }

                _ = Task.Run(() => PumpAsync(client, token), token);
            }
        }, token);
    }

    public void Sever()
    {
        _cts.Cancel();
        _listener?.Stop();
        lock (_sockets)
        {
            foreach (var s in _sockets)
            {
                s.Close();
            }

            _sockets.Clear();
        }
    }

    public ValueTask DisposeAsync()
    {
        Sever();
        return ValueTask.CompletedTask;
    }

    private async Task PumpAsync(TcpClient client, CancellationToken token)
    {
        var server = new TcpClient();
        try
        {
            await server.ConnectAsync(_host, _port, token);
            lock (_sockets)
            {
                _sockets.Add(client);
                _sockets.Add(server);
            }

            await Task.WhenAny(
                Copy(client.GetStream(), server.GetStream(), _latency, token),
                Copy(server.GetStream(), client.GetStream(), TimeSpan.Zero, token));
        }
        catch
        {
            // severed
        }
        finally
        {
            client.Close();
            server.Close();
        }
    }

    private static async Task Copy(Stream from, Stream to, TimeSpan latency, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await from.ReadAsync(buffer, token);
            if (read == 0)
            {
                return;
            }

            if (latency > TimeSpan.Zero)
            {
                await Task.Delay(latency, token);
            }

            await to.WriteAsync(buffer.AsMemory(0, read), token);
        }
    }
}
