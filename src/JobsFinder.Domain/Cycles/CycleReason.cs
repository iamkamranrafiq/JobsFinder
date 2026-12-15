using JobsFinder.Domain.Applying;

namespace JobsFinder.Domain.Cycles;

/// <summary>
/// Why a cycle is not <see cref="CycleStatus.Prepared"/>: every <see cref="ApplyReason"/> under the same name, plus what
/// can only go wrong around the run.
/// </summary>
public enum CycleReason
{
    UnknownField = 0,
    CvNotAttached = 1,
    PageLoad = 2,
    UrlNotAllowed = 3,
    FormNotRecognised = 4,
    StepNotReached = 5,
    Screenshot = 6,
    TimedOut = 7,
    BrowserUnavailable = 8,
    BrowserError = 9,
    Captcha = 10,
    LoginWall = 11,

    /// <summary>
    /// The worker stopped while the cycle was running (F0.4 edge case). No longer given since F1.3: an interrupted cycle
    /// is resumed from its stored stage (F1.3-AC1). Kept for cycles stored before that.
    /// </summary>
    Interrupted = 100,

    /// <summary>The cycle ended with an unexpected error; the log has the details.</summary>
    Unexpected = 101,

    /// <summary>The posting was gone by the time the worker started the cycle.</summary>
    PostingNotFound = 102,

    /// <summary>No CV was active any more by the time the worker started the cycle.</summary>
    NoProfile = 103,
}

public static class CycleReasons
{
    /// <summary>The cycle reason with the same name. Throws for a value that has none, so a new one cannot slip through.</summary>
    public static CycleReason From(ApplyReason reason) =>
        Enum.IsDefined(reason) && Enum.TryParse<CycleReason>(reason.ToString(), out var mapped) && Enum.IsDefined(mapped)
            ? mapped
            : throw new ArgumentOutOfRangeException(nameof(reason), reason, "This apply reason has no cycle reason.");
}
