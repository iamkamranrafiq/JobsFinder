using System.Text.Json;
using JobsFinder.Domain.BackgroundJobs;

namespace JobsFinder.Application.Cycles;

/// <summary>The background job that runs a cycle (F1.3): its payload is the cycle's id and nothing else.</summary>
public static class CycleJob
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static BackgroundJob For(Guid cycleId, DateTimeOffset now) =>
        BackgroundJob.Enqueue(BackgroundJobType.Cycle, PayloadFor(cycleId), now);

    /// <summary><c>{"cycleId":"..."}</c>.</summary>
    public static string PayloadFor(Guid cycleId) => JsonSerializer.Serialize(new CyclePayload(cycleId), Json);

    /// <exception cref="FormatException">The payload does not name a cycle.</exception>
    public static Guid ReadCycleId(string payload)
    {
        CyclePayload? read;
        try
        {
            read = JsonSerializer.Deserialize<CyclePayload>(payload, Json);
        }
        catch (JsonException e)
        {
            throw new FormatException("A cycle job payload is a JSON object with a cycle id.", e);
        }

        return read is { CycleId: var id } && id != Guid.Empty
            ? id
            : throw new FormatException("A cycle job payload names a cycle.");
    }

    private sealed record CyclePayload(Guid CycleId);
}
