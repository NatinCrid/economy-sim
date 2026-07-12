namespace EconomySim.Sim;

public enum JobKind
{
    Idle,
    BusinessManager,
    BusinessWorker,
    SettlementGovernor,
    SettlementWorker,
}

public readonly record struct Job(JobKind Kind, int? BusinessId, int? SettlementId)
{
    public static readonly Job Idle = new(JobKind.Idle, null, null);
    public static Job Manager(int businessId) => new(JobKind.BusinessManager, businessId, null);
    public static Job Worker(int businessId) => new(JobKind.BusinessWorker, businessId, null);
    public static Job Governor(int settlementId) => new(JobKind.SettlementGovernor, null, settlementId);
    public static Job SettlementHire(int settlementId) => new(JobKind.SettlementWorker, null, settlementId);

    public bool IsAssigned => Kind != JobKind.Idle;
}
