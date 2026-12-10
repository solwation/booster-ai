namespace BoosterAI;

/// <summary>Usage-only presentation of a reported percentage window; credit balances are never inferred.</summary>
public sealed record UsageQuotaRow(LimitRow Row)
{
    public bool HasRemaining => Row.Known && !Row.Absent && !Row.Credits && double.IsFinite(Row.Used);
    public string Remaining => HasRemaining
        ? Loc.Format("usage.detail.remaining", LimitPercent.Text(LimitPercent.Remaining(Row.Used))) : "";
    public string Name => HasRemaining ? Row.Name + ", " + Remaining : Row.Name;
}

public sealed partial class UsageDetailViewModel
{
    public IReadOnlyList<UsageQuotaRow> QuotaRows => LimitRows.Select(row => new UsageQuotaRow(row)).ToArray();
}
