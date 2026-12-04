namespace PhotoViewer.Shared;

internal readonly record struct ToolbarCommandState(bool AtPhysical100, bool AnalysisVisible, bool Enhanced)
{
    internal static ToolbarCommandState From(double? physicalScale, bool analysisVisible, bool enhanced)
        => new(physicalScale is double scale && Math.Abs(scale - 1) <= 1e-6, analysisVisible, enhanced);

    internal bool IsActive(string command) => command switch
    {
        "Fit" => AtPhysical100,
        "ToggleAnalysisView" => AnalysisVisible,
        "ToggleEnhance" => Enhanced,
        _ => false,
    };
}
