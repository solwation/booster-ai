namespace BoosterAI;

internal enum QuotaReadStatus { Unchecked, Current, Failed, Unavailable, Authentication }

internal sealed class QuotaReadException(QuotaReadStatus status) : Exception
{
    internal QuotaReadStatus Status { get; } = status;
}

/// <summary>Shared cadence for read-only provider status calls. A reset prompts one early retry, never a polling loop.</summary>
internal static class QuotaRefresh
{
    internal static TimeSpan RetryInterval(int failures) => TimeSpan.FromMinutes(failures == 0 ? 5 : Math.Min(30, Math.Pow(2, Math.Min(failures - 1, 5))));

    /// <summary>
    /// The failure count after another failed read. One that waits for the user (a login, an update of the agent) does not back off (#782):
    /// the values are back within the usual five minutes after they did it.
    /// </summary>
    internal static int CountFailure(int failures, QuotaReadStatus status) =>
        status is QuotaReadStatus.Authentication or QuotaReadStatus.Unavailable ? 0 : failures + 1;

    internal static bool CrossedReset(AccountLimits limits, DateTimeOffset attemptedAt, DateTimeOffset now) =>
        new[] { limits.Session, limits.Week, limits.Fable }.Any(w => w?.ResetsAt is { } reset && reset > attemptedAt && reset <= now);
}
