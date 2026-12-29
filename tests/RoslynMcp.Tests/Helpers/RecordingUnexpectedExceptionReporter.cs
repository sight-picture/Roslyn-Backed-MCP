using RoslynMcp.Core.Services;

namespace RoslynMcp.Tests.Helpers;

/// <summary>
/// Recording <see cref="IUnexpectedExceptionReporter"/> double. Captures each report and
/// delegates the projection to <see cref="PublicExceptionDetailPolicy"/>.
/// </summary>
internal sealed class RecordingUnexpectedExceptionReporter : IUnexpectedExceptionReporter
{
    private readonly Func<int, string?> _correlationIdForReportCount;

    public RecordingUnexpectedExceptionReporter(string? correlationId = null)
        : this(_ => correlationId)
    {
    }

    public RecordingUnexpectedExceptionReporter(Func<int, string?> correlationIdForReportCount)
    {
        _correlationIdForReportCount = correlationIdForReportCount;
    }

    public List<(Exception Exception, UnexpectedExceptionCategory Category)> Reports { get; } = [];

    public UnexpectedExceptionDetails? LastDetails { get; private set; }

    public int ReportCount => Reports.Count;

    public IReadOnlyList<UnexpectedExceptionCategory> Categories =>
        Reports.ConvertAll(report => report.Category);

    public UnexpectedExceptionCategory? Category =>
        Reports.Count == 0 ? null : Reports[^1].Category;

    public ServerUnexpectedExceptionDiagnostic? ServerDiagnostic => LastDetails?.Server;

    public UnexpectedExceptionDetails ReportUnexpected(
        Exception exception,
        UnexpectedExceptionCategory category)
    {
        Reports.Add((exception, category));
        LastDetails = PublicExceptionDetailPolicy.ProjectUnexpected(
            exception,
            _correlationIdForReportCount(Reports.Count));
        return LastDetails;
    }
}
