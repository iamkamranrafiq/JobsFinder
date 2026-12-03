using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using JobsFinder.Application.Cycles;
using JobsFinder.Domain.Cycles;

namespace JobsFinder.IntegrationTests.Cycles;

internal static class CycleSupport
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static async Task<HttpResponseMessage> RunAsync(HttpClient client, Guid postingId) =>
        await client.PostAsJsonAsync("/api/cycles/run", new { jobPostingId = postingId });

    public static async Task<CycleDto> GetAsync(HttpClient client, Guid id)
    {
        using var response = await client.GetAsync($"/api/cycles/{id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CycleDto>(Json))!;
    }

    /// <summary>Polls as the page does, until the cycle has its outcome or the time is up.</summary>
    public static async Task<CycleDto> WaitUntilFinishedAsync(HttpClient client, Guid id, TimeSpan limit)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            var cycle = await GetAsync(client, id);
            if (cycle.Status is CycleStatus.Prepared or CycleStatus.NeedsYou or CycleStatus.Failed)
            {
                return cycle;
            }

            Assert.True(TimeProvider.System.GetElapsedTime(started) < limit, $"Cycle still {cycle.Status} at {cycle.Stage} after {limit}.");
            await Task.Delay(250);
        }
    }
}
