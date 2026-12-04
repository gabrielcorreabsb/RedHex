using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RedHexLauncher.Services;

namespace RedHexLauncher;

/// <summary>
/// The pre-flight checklist as a reusable panel. MainWindow hosts one below
/// the Home summary; the Smoke tab reads the same report so the two screens agree.
/// </summary>
public partial class PreflightPanel : UserControl
{
    /// <summary>Raised when the checklist changes, so the host can enable or block Launch.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised when the user asks for a shader warm from the row action.</summary>
    public event EventHandler? WarmRequested;

    /// <summary>Raised when the user clicks a contextual row action, passing the <see cref="PreflightRow.Id"/>.</summary>
    public event EventHandler<string>? ActionRequested;

    public PreflightReport? Report { get; private set; }

    /// <summary>True when the user has overridden a red row.</summary>
    public bool OverrideTicked => ChkRunAnyway.IsChecked == true;

    /// <summary>True when Launch must stay disabled.</summary>
    public bool BlocksLaunch => Report?.BlocksLaunch(OverrideTicked) ?? false;

    public PreflightPanel()
    {
        InitializeComponent();
        Loaded += (_, _) => { if (Report == null) Refresh(); };
    }

    /// <summary>Re-reads the machine and repaints every row.</summary>
    public void Refresh(string? rootDir = null, HardwareReport? hw = null, string? activeProfile = null, bool customized = false)
    {
        rootDir ??= ConfigStore.FindRootDir();
        hw ??= HardwareDetector.Detect();

        var runtimeExe = ProcessRunner.RuntimeExePath(rootDir);
        var sha = ConfigStore.ComputeSha256(runtimeExe);

        // A marker for another build is dropped here, so the row cannot stay
        // stale after the runtime exe has been replaced.
        ShaderCache.Reconcile(rootDir, sha);

        var facts = Preflight.Detect(rootDir, hw, ShaderCache.Read(rootDir), sha, activeProfile, customized);
        Show(Preflight.Evaluate(facts));
    }

    /// <summary>Returns the localized action label for a red or actionable amber row, or null when none applies.</summary>
    public static string? ActionLabelFor(PreflightRow row)
    {
        if (row.Severity == PreflightSeverity.Green || row.Informational)
            return null;

        return row.Id switch
        {
            Preflight.RowShaderCache => Strings.Get("Cache_WarmNow"),
            Preflight.RowMemory => Strings.Get("Preflight_Action_Pagefile"),
            Preflight.RowRuntimeFiles => Strings.Get("Preflight_Action_Verify"),
            Preflight.RowProcesses when row.Severity == PreflightSeverity.Red => Strings.Get("Preflight_Recheck"),
            Preflight.RowGpu when row.Severity == PreflightSeverity.Red &&
                                  string.Equals(row.Hint, Strings.Get("Preflight_Hint_GpuNoAmd"), StringComparison.Ordinal)
                => Strings.Get("Hw_OpenNvidiaFork"),
            _ => null
        };
    }

    /// <summary>Paints a report the caller already computed (tests and the Smoke tab use this).</summary>
    public void Show(PreflightReport report)
    {
        Report = report;
        ListRows.ItemsSource = report.Rows
            .Select(r =>
            {
                var action = ActionLabelFor(r);
                var (bg, border, fg) = BadgeBrushesFor(r.Severity);
                return new RowView(
                    RowId: r.Id,
                    StatusText: r.StatusText,
                    BadgeBackground: bg,
                    BadgeBorder: border,
                    BadgeForeground: fg,
                    Label: r.Label,
                    Detail: r.Detail,
                    Hint: r.Hint,
                    ActionText: action ?? "",
                    ActionVisibility: string.IsNullOrEmpty(action) ? Visibility.Collapsed : Visibility.Visible);
            })
            .ToList();

        bool anyRed = report.HasRed;
        ChkRunAnyway.IsEnabled = anyRed;
        if (!anyRed) ChkRunAnyway.IsChecked = false;

        TxtVerdict.Text = report.Summary(OverrideTicked);
        TxtVerdict.Foreground = (Brush)FindResource(
            report.HasRed ? "StatusError" : report.AmberCount > 0 ? "StatusWarn" : "StatusOk");

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private (Brush Bg, Brush Border, Brush Fg) BadgeBrushesFor(PreflightSeverity severity) => severity switch
    {
        PreflightSeverity.Green => (
            (Brush)FindResource("StatusOkBg"),
            (Brush)FindResource("StatusOkBorder"),
            (Brush)FindResource("StatusOk")),
        PreflightSeverity.Amber => (
            (Brush)FindResource("StatusWarnBg"),
            (Brush)FindResource("StatusWarnBorder"),
            (Brush)FindResource("StatusWarn")),
        _ => (
            (Brush)FindResource("StatusErrorBg"),
            (Brush)FindResource("StatusErrorBorder"),
            (Brush)FindResource("StatusError"))
    };

    private void BtnRecheck_Click(object sender, RoutedEventArgs e) => Refresh();

    private void BtnRowAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is string rowId)
        {
            if (rowId == Preflight.RowShaderCache)
                WarmRequested?.Invoke(this, EventArgs.Empty);
            ActionRequested?.Invoke(this, rowId);
        }
    }

    private void ChkRunAnyway_Changed(object sender, RoutedEventArgs e)
    {
        if (Report == null) return;
        TxtVerdict.Text = Report.Summary(OverrideTicked);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A row shaped for the item template, with brushes and visibility resolved once.</summary>
    private sealed record RowView(
        string RowId,
        string StatusText,
        Brush BadgeBackground,
        Brush BadgeBorder,
        Brush BadgeForeground,
        string Label,
        string Detail,
        string Hint,
        string ActionText,
        Visibility ActionVisibility);
}
