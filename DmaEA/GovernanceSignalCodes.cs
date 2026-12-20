using TinadecCore.Contracts.Dtos;

namespace TinadecCore.DmaEA;

/// <summary>
/// Governance and isolation red-line signal codes (alias of <see cref="UnifiedGovernanceSignalCodes"/>),
/// retained after removing <c>DmaEA/LiveExplainer/</c> so <see cref="RunContextDiagnosticsService"/> stays unchanged.
/// </summary>
public static class GovernanceSignalCodes
{
    public const string ApprovalRejected = UnifiedGovernanceSignalCodes.ApprovalRejected;
    public const string FsNotObserved = UnifiedGovernanceSignalCodes.FsNotObserved;
    public const string FsStaleVersion = UnifiedGovernanceSignalCodes.FsStaleVersion;
    public const string WorktreeGuard = UnifiedGovernanceSignalCodes.WorktreeGuard;
    public const string WriteScopeLocked = UnifiedGovernanceSignalCodes.WriteScopeLocked;
    public const string Timeout = UnifiedGovernanceSignalCodes.Timeout;
    public const string SameArgsRetry = UnifiedGovernanceSignalCodes.SameArgsRetry;
    public const string LoopDetected = UnifiedGovernanceSignalCodes.LoopDetected;
    public const string ContextPressure = UnifiedGovernanceSignalCodes.ContextPressure;

    public static readonly IReadOnlyList<string> Ordered = UnifiedGovernanceSignalCodes.Ordered;

    public static readonly IReadOnlySet<string> All = UnifiedGovernanceSignalCodes.All;

    public static string DefaultSeverity(string code) => UnifiedGovernanceSignalCodes.DefaultSeverity(code);
}
