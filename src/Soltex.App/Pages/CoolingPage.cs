using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Soltex.App.Controls;
using Soltex.App.Settings;
using Soltex.App.Shell;
using Soltex.Audio.UI;
using Soltex.Cooling;
using Soltex.Cooling.Board;
using Soltex.Cooling.Devices;
using Soltex.Cooling.Sensors;

namespace Soltex.App.Pages;

/// <summary>
/// Cooling: the Kraken's pump and radiator fans, the case fans on the NZXT fan controller and the graphics card's
/// temperature, live; a switch per device; presets and a curve editor. The readings refresh every second while the page
/// is shown. Control lives in <see cref="CoolingService"/>, which keeps running with the page closed.
/// </summary>
public sealed class CoolingPage : UserControl, IShellPage
{
    internal static readonly IReadOnlyList<SearchEntry> Entries =
    [
        new("Cooling", "Cooling", Destination.Cooling, "top", ["fans", "fan speed", "noise", "loud", "quiet", "temperature"]),
        new("Pump and radiator fans", "Cooling", Destination.Cooling, "kraken", ["Kraken", "AIO", "liquid", "coolant", "pump speed", "NZXT"]),
        new("Case fans", "Cooling", Destination.Cooling, "case", ["fan controller", "RGB & Fan Controller", "chassis fans", "NZXT"]),
        new("Fan curves", "Cooling", Destination.Cooling, "curves", ["fan curve", "preset", "quiet", "balanced", "performance", "Fan Control"]),
        new("Graphics card temperature", "Cooling", Destination.Cooling, "gpu", ["GPU", "graphics card fans", "NVIDIA"]),
        new("Motherboard fans", "Cooling", Destination.Cooling, "board", ["fan headers", "CPU fan", "chassis fans", "BIOS", "processor temperature", "CPU temperature", "fan hub"])
    ];

    /// <summary>One line under each control, saying what it does (as SettingDescriptions does for Windows settings).</summary>
    internal static readonly IReadOnlyDictionary<string, string> Descriptions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["kraken.control"] = "Soltex stores your curves in the Kraken, so they keep working when Soltex is closed. Off leaves the curves it stored last.",
        ["case.control"] = "Soltex sets the case fans every two seconds from the temperature below. When Soltex is closed or this is off, they stay at 40%.",
        ["case.source"] = "Coolant changes slowly and keeps the fans steady; the graphics card reacts to games sooner.",
        ["preset"] = "Quiet keeps the lowest speeds longest, Balanced speeds up sooner, Performance starts higher.",
        ["curve"] = "Drag a point to change it. Double-click to add or remove a point. The pump never goes below 30% and fans never below 25%.",
        ["gpu"] = "Read only. The graphics driver keeps controlling the card's own fans.",
        ["board.control"] = "The Soltex cooling helper sets the motherboard's fan headers from the processor temperature. It is a Windows service that runs as administrator, so turning this on asks for permission once. When it stops, the BIOS takes the fans back.",
        ["board.silent"] = "For fans on a hub or splitter that doesn't report their speed. Leave this off if a pump is plugged into the motherboard.",
        ["board.helper"] = "Installed under Program Files and started with Windows; the BIOS curve applies until it starts. Uninstalling Soltex removes it."
    };

    /// <summary>Render captures show made-up readings instead of opening the devices.</summary>
    internal static bool Preview { get; set; }

    private sealed record CurveTab(CoolingTarget Target, string Label);
    private static readonly CurveTab[] Tabs = [new(CoolingTarget.Pump, "Pump"), new(CoolingTarget.RadiatorFans, "Radiator fans"), new(CoolingTarget.CaseFans, "Case fans"), new(CoolingTarget.BoardFans, "Motherboard fans")];
    private static readonly string[] PresetNames = ["Quiet", "Balanced", "Performance", "Custom"];
    private static readonly string[] SourceNames = ["Coolant temperature", "Graphics card temperature"];

    private readonly ShellContext context;
    private readonly PageAnchors anchors = new();
    private readonly StackPanel conflictRows = new(), problemRows = new();
    private readonly CheckBox krakenSwitch, caseSwitch;
    private readonly TextBlock krakenNote = Note(), caseNote = Note();
    private readonly TextBlock coolantValue = Value(), pumpValue = Value(), radiatorValue = Value(), gpuName = new(), gpuValue = Value();
    private readonly TextBlock[] fanValues = [Value(), Value(), Value()];
    private readonly Border[] fanRows = new Border[FanControllerProtocol.Channels];
    private readonly Border krakenMissing, controllerMissing, gpuRow;
    private readonly List<Border> krakenRows = [], controllerRows = [];
    private readonly ComboBox presetBox, sourceBox;
    private readonly ListBox curveTabs;
    private readonly FanCurveEditor editor = new() { Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock curveNote = Note();
    private readonly CheckBox boardSwitch, silentSwitch;
    private readonly TextBlock boardNote = Note(), cpuValue = Value(), helperText = Note();
    private readonly Button helperButton = new(), helperRemove = new() { Content = "Remove helper" };
    private readonly StackPanel boardHeaders = new();
    private readonly Border cpuRow, helperRow;
    private bool helperBusy;
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromSeconds(1) };
    private CoolingSnapshot snapshot = CoolingSnapshot.Empty;
    private bool loading, shown;

    internal CoolingPage(ShellContext context)
    {
        this.context = context;
        StackPanel page = new();
        TextBlock title = new() { Text = "Cooling", Style = (Style)FindResource("Shell.PageTitle"), Margin = new Thickness(0, 0, 0, 20) };
        page.Children.Add(title);
        anchors.Add("top", title);
        page.Children.Add(conflictRows);
        page.Children.Add(problemRows);

        page.Children.Add(Section("Kraken 2023", "Inspired by liquidctl", first: true));
        krakenMissing = Row("No Kraken found", "Soltex controls the NZXT Kraken 2023 over USB, without NZXT software.", null);
        page.Children.Add(krakenMissing);
        krakenSwitch = Switch("Control pump and radiator fans");
        krakenSwitch.Checked += (_, _) => Update(s => s with { ControlKraken = true });
        krakenSwitch.Unchecked += (_, _) => Update(s => s with { ControlKraken = false });
        krakenRows.Add(Row("Control pump and radiator fans", Descriptions["kraken.control"], krakenSwitch, krakenNote));
        krakenRows.Add(Row("Coolant", null, coolantValue));
        krakenRows.Add(Row("Pump", null, pumpValue));
        krakenRows.Add(Row("Radiator fans", null, radiatorValue));
        foreach (Border row in krakenRows) page.Children.Add(row);
        anchors.Add("kraken", krakenSwitch);

        page.Children.Add(Section("Case fans", "NZXT RGB & Fan Controller"));
        controllerMissing = Row("No fan controller found", "Soltex controls the NZXT RGB & Fan Controller and Smart Device V2 over USB.", null);
        page.Children.Add(controllerMissing);
        caseSwitch = Switch("Control case fans");
        caseSwitch.Checked += (_, _) => Update(s => s with { ControlCaseFans = true });
        caseSwitch.Unchecked += (_, _) => Update(s => s with { ControlCaseFans = false });
        controllerRows.Add(Row("Control case fans", Descriptions["case.control"], caseSwitch, caseNote));
        sourceBox = new ComboBox { Width = 230, ItemsSource = SourceNames, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(sourceBox, "Case fans follow");
        AutomationProperties.SetHelpText(sourceBox, Descriptions["case.source"]);
        sourceBox.SelectionChanged += (_, _) =>
        {
            if (sourceBox.SelectedIndex < 0) return;
            Update(s => s.WithCaseSource(sourceBox.SelectedIndex == 1 ? CurveSource.GraphicsCard : CurveSource.Coolant));
        };
        controllerRows.Add(Row("Case fans follow", Descriptions["case.source"], sourceBox));
        for (int i = 0; i < fanRows.Length; i++)
        {
            fanRows[i] = Row(FormattableString.Invariant($"Fan {i + 1}"), null, fanValues[i]);
            controllerRows.Add(fanRows[i]);
        }
        foreach (Border row in controllerRows) page.Children.Add(row);
        anchors.Add("case", caseSwitch);

        page.Children.Add(Section("Graphics card", null));
        gpuName.Text = "Graphics card";
        gpuRow = Row(gpuName, Descriptions["gpu"], gpuValue);
        page.Children.Add(gpuRow);
        anchors.Add("gpu", gpuRow);

        page.Children.Add(Section("Motherboard fans", "Uses LibreHardwareMonitor"));
        boardSwitch = Switch("Control motherboard fans");
        boardSwitch.Checked += async (_, _) => await TurnBoardOnAsync();
        boardSwitch.Unchecked += (_, _) => Update(s => s with { ControlBoardFans = false });
        page.Children.Add(Row("Control motherboard fans", Descriptions["board.control"], boardSwitch, boardNote));
        anchors.Add("board", boardSwitch);
        helperButton.Style = (Style)FindResource("Studio.PrimaryButton");
        helperButton.VerticalAlignment = VerticalAlignment.Center;
        helperButton.Click += async (_, _) => await InstallHelperAsync();
        helperRemove.Style = (Style)FindResource("Studio.GhostButton");
        helperRemove.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(helperRemove, "Remove the cooling helper");
        helperRemove.Click += async (_, _) => await RemoveHelperAsync();
        StackPanel helperButtons = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        helperButtons.Children.Add(helperRemove);
        helperButtons.Children.Add(helperButton);
        helperRow = Row("Cooling helper", Descriptions["board.helper"], helperButtons, helperText);
        page.Children.Add(helperRow);
        silentSwitch = Switch("Also drive headers that report no speed");
        silentSwitch.Checked += (_, _) => Update(s => s with { BoardIncludeSilent = true });
        silentSwitch.Unchecked += (_, _) => Update(s => s with { BoardIncludeSilent = false });
        page.Children.Add(Row("Also drive headers that report no speed", Descriptions["board.silent"], silentSwitch));
        cpuRow = Row("Processor", null, cpuValue);
        page.Children.Add(cpuRow);
        page.Children.Add(boardHeaders);

        page.Children.Add(Section("Fan curves", "Inspired by Fan Control"));
        presetBox = new ComboBox { Width = 180, ItemsSource = PresetNames, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(presetBox, "Preset");
        AutomationProperties.SetHelpText(presetBox, Descriptions["preset"]);
        presetBox.SelectionChanged += (_, _) =>
        {
            if (presetBox.SelectedIndex is < 0 or > 2) return;
            Update(s => s.WithPreset((CoolingPreset)presetBox.SelectedIndex));
        };
        page.Children.Add(Row("Preset", Descriptions["preset"], presetBox));
        anchors.Add("curves", presetBox);

        curveTabs = new ListBox
        {
            ItemsSource = Tabs,
            DisplayMemberPath = nameof(CurveTab.Label),
            SelectedIndex = 0,
            Background = null,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 6)
        };
        curveTabs.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(WrapPanel)));
        curveTabs.ItemContainerStyle = new Style(typeof(ListBoxItem), (Style)FindResource("Studio.SegmentItem"));
        AutomationProperties.SetName(curveTabs, "Curve to edit");
        curveTabs.SelectionChanged += (_, _) => ShowCurve();
        editor.Height = 240;
        editor.EditCompleted += (_, _) => SaveCurve();
        editor.CurveChanged += (_, _) => curveNote.Text = CurveText();
        Button reset = new() { Content = "Reset to preset", Style = (Style)FindResource("Studio.GhostButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
        AutomationProperties.SetHelpText(reset, "Puts every curve back to the Quiet, Balanced or Performance preset you picked last");
        reset.Click += (_, _) => Update(s => s.WithPreset(s.Preset == CoolingPreset.Custom ? CoolingPreset.Quiet : s.Preset));
        StackPanel curvePanel = new();
        curvePanel.Children.Add(curveTabs);
        curvePanel.Children.Add(editor);
        TextBlock help = Note();
        help.Style = (Style)FindResource("Shell.Secondary");
        curveNote.Style = (Style)FindResource("Shell.Secondary");
        help.Text = Descriptions["curve"];
        help.Visibility = Visibility.Visible;
        help.Margin = new Thickness(0, 8, 0, 0);
        curvePanel.Children.Add(help);
        curveNote.Visibility = Visibility.Visible;
        curvePanel.Children.Add(curveNote);
        curvePanel.Children.Add(reset);
        page.Children.Add(new Border { Style = (Style)FindResource("Studio.Row"), Child = curvePanel });

        Grid frame = new();
        frame.SetResourceReference(MarginProperty, "Shell.PagePadding");
        ColumnDefinition column = new() { Width = new GridLength(1, GridUnitType.Star) };
        column.SetResourceReference(ColumnDefinition.MaxWidthProperty, "Shell.PageMaxWidth");
        frame.ColumnDefinitions.Add(column);
        frame.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        frame.Children.Add(page);
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, Content = frame };

        refresh.Tick += (_, _) => ShowSnapshot(Current());
        context.Services.Settings.Changed += _ => Dispatcher.InvokeAsync(RefreshSettings);
        RefreshSettings();
        ShowSnapshot(Current());
    }

    private CoolingSnapshot Current() => Preview ? PreviewSnapshot(context.Services.Settings.Current.Cooling) : context.Services.Cooling.Snapshot;

    public Destination Destination => Destination.Cooling;
    public string Title => "Cooling";
    public FrameworkElement View => this;
    public IEnumerable<SearchEntry> SearchEntries() => Entries;
    public bool Reveal(string anchor) => anchors.Reveal(anchor);

    public void OnShown()
    {
        shown = true;
        if (!Preview) context.Services.Cooling.SetWatching(true);
        refresh.Start();
        ShowSnapshot(Current());
    }

    public void OnHidden()
    {
        shown = false;
        refresh.Stop();
        if (!Preview) context.Services.Cooling.SetWatching(false);
    }

    internal bool IsWatching => shown;
    internal CheckBox KrakenSwitch => krakenSwitch;
    internal CheckBox CaseSwitch => caseSwitch;
    internal ComboBox PresetBox => presetBox;
    internal ComboBox SourceBox => sourceBox;
    internal ListBox CurveTabs => curveTabs;
    internal FanCurveEditor Editor => editor;
    internal StackPanel ConflictRows => conflictRows;
    internal StackPanel ProblemRows => problemRows;
    internal TextBlock CoolantValue => coolantValue;
    internal TextBlock PumpValue => pumpValue;
    internal TextBlock FanValue(int index) => fanValues[index];
    internal TextBlock KrakenNote => krakenNote;

    private CoolingTarget SelectedTarget => curveTabs.SelectedItem is CurveTab tab ? tab.Target : CoolingTarget.Pump;

    /// <summary>Shows the saved choices: switches, source, preset and the selected curve.</summary>
    internal void RefreshSettings()
    {
        loading = true;
        try
        {
            CoolingSettings s = context.Services.Settings.Current.Cooling;
            krakenSwitch.IsChecked = s.ControlKraken;
            caseSwitch.IsChecked = s.ControlCaseFans;
            sourceBox.SelectedIndex = s.CaseSource == CurveSource.GraphicsCard ? 1 : 0;
            boardSwitch.IsChecked = s.ControlBoardFans;
            silentSwitch.IsChecked = s.BoardIncludeSilent;
            presetBox.SelectedIndex = (int)s.Preset;
            ShowCurve();
        }
        finally { loading = false; }
    }

    private void ShowCurve()
    {
        CoolingSettings s = context.Services.Settings.Current.Cooling;
        CoolingTarget target = SelectedTarget;
        CurveSource source = s.SourceFor(target);
        string name = Tabs.First(t => t.Target == target).Label;
        editor.SetCurve(s.CurveFor(target), CurveRange.For(source), CoolingSettings.MinimumFor(target), name);
        editor.CurrentTemperature = SourceTemperature(target, snapshot);
        curveNote.Text = CurveText();
    }

    private string CurveText()
    {
        CoolingTarget target = SelectedTarget;
        CurveRange range = CurveRange.For(context.Services.Settings.Current.Cooling.SourceFor(target));
        string axis = context.Services.Settings.Current.Cooling.SourceFor(target) switch
        {
            CurveSource.GraphicsCard => "graphics card temperature",
            CurveSource.Processor => "processor temperature",
            _ => "coolant temperature"
        };
        return FormattableString.Invariant($"Follows the {axis}; 100% from {range.FullSpeed} °C. Points: {editor.Curve}.");
    }

    private void SaveCurve()
    {
        FanCurve curve = editor.Curve;
        CoolingTarget target = SelectedTarget;
        Update(s => s.WithCurve(target, curve));
    }

    private static double? SourceTemperature(CoolingTarget target, CoolingSnapshot shown) => target switch
    {
        CoolingTarget.CaseFans => shown.FanController?.SourceTemperature ?? shown.Kraken?.Coolant,
        CoolingTarget.BoardFans => shown.Board?.Reading?.Sample.CpuTemperature,
        _ => shown.Kraken?.Coolant
    };

    /// <summary>Shows one set of readings. Rows of a device that isn't connected are replaced by one "not found" row.</summary>
    internal void ShowSnapshot(CoolingSnapshot value)
    {
        snapshot = value;
        ShowConflicts(value.Conflicts);
        ShowProblems(value.Problems);

        bool hasKraken = value.Kraken is not null;
        krakenMissing.Visibility = hasKraken || !value.Searched ? Visibility.Collapsed : Visibility.Visible;
        foreach (Border row in krakenRows) row.Visibility = hasKraken || !value.Searched ? Visibility.Visible : Visibility.Collapsed;
        if (value.Kraken is { } k)
        {
            coolantValue.Text = k.Coolant is { } c ? c.ToString("0.0", CultureInfo.CurrentCulture) + " °C" : "No reading";
            pumpValue.Text = Speed(k.PumpRpm, k.PumpDuty);
            radiatorValue.Text = Speed(k.FanRpm, k.FanDuty);
            krakenNote.Text = StateText(k.State, "Kraken");
        }
        else
        {
            coolantValue.Text = pumpValue.Text = radiatorValue.Text = value.Searched ? "" : "Looking…";
            krakenNote.Text = "";
        }
        krakenNote.Visibility = krakenNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        bool hasController = value.FanController is not null;
        controllerMissing.Visibility = hasController || !value.Searched ? Visibility.Collapsed : Visibility.Visible;
        foreach (Border row in controllerRows) row.Visibility = hasController || !value.Searched ? Visibility.Visible : Visibility.Collapsed;
        if (value.FanController is { } f)
        {
            for (int i = 0; i < fanValues.Length; i++)
            {
                FanReading fan = f.Fans[i];
                fanValues[i].Text = fan.Kind == FanKind.None ? "No fan" : Speed(fan.Rpm, fan.Duty);
            }
            caseNote.Text = StateText(f.State, "case fans");
        }
        else
        {
            foreach (TextBlock text in fanValues) text.Text = value.Searched ? "" : "Looking…";
            caseNote.Text = "";
        }
        caseNote.Visibility = caseNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (value.GraphicsCard is { } g)
        {
            gpuName.Text = g.Name;
            string fans = g.FanRpm is { } rpm ? " · fans " + rpm.ToString("N0", CultureInfo.CurrentCulture) + " rpm" : g.FanPercent is { } p ? " · fans " + p.ToString(CultureInfo.CurrentCulture) + "%" : "";
            gpuValue.Text = g.Temperature.ToString("0", CultureInfo.CurrentCulture) + " °C" + fans;
        }
        else
        {
            gpuName.Text = "Graphics card";
            gpuValue.Text = value.Searched ? "No reading" : "Looking…";
        }
        ShowBoard(value.Board);
        editor.CurrentTemperature = SourceTemperature(SelectedTarget, value);
    }

    /// <summary>The motherboard part: the helper's state and button, the processor temperature and each header with a fan.</summary>
    private void ShowBoard(BoardView? board)
    {
        ICoolingHelperSetup setup = context.Services.CoolingHelper;
        HelperState state = board?.State ?? HelperState.NotInstalled;
        BoardReading? reading = board?.Reading;
        bool outdated = reading is not null && !string.Equals(reading.HelperVersion, AppVersion, StringComparison.Ordinal);
        helperText.Text = state switch
        {
            HelperState.Running => outdated ? "Running an older version (" + reading!.HelperVersion + "). Update it to match Soltex." : "Running.",
            HelperState.NotAnswering => "Installed, but not answering. It may be starting; reinstalling it starts it again.",
            _ => setup.Available ? "Not installed." : "Not included in this copy of Soltex."
        };
        helperText.Visibility = Visibility.Visible;
        helperButton.Content = state == HelperState.NotInstalled ? "Install helper" : outdated || state == HelperState.NotAnswering ? "Reinstall helper" : null;
        helperButton.Visibility = helperButton.Content is null || !setup.Available ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(helperButton, (helperButton.Content as string ?? "Install helper") + ": the cooling helper");
        helperRemove.Visibility = state == HelperState.NotInstalled ? Visibility.Collapsed : Visibility.Visible;
        helperButton.IsEnabled = helperRemove.IsEnabled = !helperBusy;
        bool anyFan = reading is not null && (reading.Sample.Headers.Any(h => h.Rpm > 0 || h.Managed) || context.Services.Settings.Current.Cooling.BoardIncludeSilent);
        boardNote.Text = reading is null ? ""
            : !anyFan ? "No fan is turning on the motherboard's headers, so there is nothing for the helper to drive."
            : reading.FullSpeed ? StateText(ControlState.FullSpeed, "motherboard fans")
            : reading.Following ? StateText(ControlState.Following, "motherboard fans") : "";
        boardNote.Visibility = boardNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        cpuRow.Visibility = reading is null ? Visibility.Collapsed : Visibility.Visible;
        cpuValue.Text = reading?.Sample.CpuTemperature is { } cpu ? cpu.ToString("0", CultureInfo.CurrentCulture) + " °C" : "No reading";
        BoardHeader[] headers = reading is null ? [] : [.. reading.Sample.Headers.Where(h => h.Rpm > 0 || h.Managed)];
        string key = string.Join("|", headers.Select(h => h.Id));
        if (!Equals(boardHeaders.Tag, key))
        {
            boardHeaders.Children.Clear();
            foreach (BoardHeader header in headers) boardHeaders.Children.Add(Row(header.Name, null, Value()));
            boardHeaders.Tag = key;
        }
        for (int i = 0; i < headers.Length && i < boardHeaders.Children.Count; i++)
        {
            BoardHeader header = headers[i];
            if (boardHeaders.Children[i] is Border { Child: Panel row } && row.Children.OfType<TextBlock>().LastOrDefault() is { } value)
                value.Text = header.Rpm.ToString("N0", CultureInfo.CurrentCulture) + " rpm" + (header.Duty is { } d ? " · " + d.ToString(CultureInfo.CurrentCulture) + "%" : "")
                    + (header.Managed ? "" : " · BIOS");
        }
    }

    internal static string AppVersion { get; } =
        typeof(CoolingPage).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "";

    private async Task TurnBoardOnAsync()
    {
        if (loading) return;
        if (snapshot.Board?.State is HelperState.Running or HelperState.NotAnswering || Preview)
        {
            Update(s => s with { ControlBoardFans = true });
            return;
        }
        if (!await InstallHelperAsync())
        {
            loading = true;
            try { boardSwitch.IsChecked = false; }
            finally { loading = false; }
            return;
        }
        Update(s => s with { ControlBoardFans = true });
    }

    /// <summary>Installs or updates the helper through the permission prompt; true when it worked.</summary>
    internal async Task<bool> InstallHelperAsync()
    {
        if (helperBusy) return false;
        helperBusy = true;
        ShowBoard(snapshot.Board);
        try
        {
            string? problem = await context.Services.CoolingHelper.InstallAsync();
            if (problem is not null)
            {
                context.ShowNotice(NoticeSeverity.Caution, problem);
                return false;
            }
            context.Services.Report(NoticeSeverity.Information, "Cooling", "Installed the Soltex cooling helper for the motherboard fans.");
            context.Services.Cooling.RefreshBoard();
            return true;
        }
        finally
        {
            helperBusy = false;
            ShowBoard(snapshot.Board);
        }
    }

    private async Task RemoveHelperAsync()
    {
        if (helperBusy) return;
        helperBusy = true;
        ShowBoard(snapshot.Board);
        try
        {
            string? problem = await context.Services.CoolingHelper.RemoveAsync();
            if (problem is not null)
            {
                context.ShowNotice(NoticeSeverity.Caution, problem);
                return;
            }
            Update(s => s with { ControlBoardFans = false });
            context.Services.Report(NoticeSeverity.Information, "Cooling", "Removed the Soltex cooling helper; the BIOS controls the motherboard fans.");
            context.ShowNotice(NoticeSeverity.Success, "The cooling helper is removed. The BIOS controls the motherboard fans again.");
            context.Services.Cooling.RefreshBoard();
        }
        finally
        {
            helperBusy = false;
            ShowBoard(snapshot.Board);
        }
    }

    internal static string Speed(int rpm, int duty) =>
        rpm.ToString("N0", CultureInfo.CurrentCulture) + " rpm · " + duty.ToString(CultureInfo.CurrentCulture) + "%";

    internal static string StateText(ControlState state, string device) => state switch
    {
        ControlState.Waiting => "Waiting: another program sets the " + device + ". Turn it off above.",
        ControlState.Following => "Following your curves.",
        ControlState.FullSpeed => "Running at full speed for safety. See the message above.",
        ControlState.Failed => "Not following your curves. See the message above.",
        _ => ""
    };

    private void ShowConflicts(IReadOnlyList<CoolingConflict> conflicts)
    {
        if (conflictRows.Children.Count == conflicts.Count && conflictRows.Children.OfType<Border>().Select(b => b.Tag as string).SequenceEqual(conflicts.Select(c => c.Id))) return;
        conflictRows.Children.Clear();
        foreach (CoolingConflict conflict in conflicts)
        {
            Button? action = null;
            if (conflict.CanTurnOff)
            {
                action = new Button { Content = "Turn it off", Style = (Style)FindResource("Studio.PrimaryButton"), VerticalAlignment = VerticalAlignment.Center };
                AutomationProperties.SetName(action, "Turn off " + conflict.Name);
                CoolingConflict chosen = conflict;
                action.Click += async (_, _) =>
                {
                    action.IsEnabled = false;
                    string? problem = await context.Services.Cooling.TurnOffAsync(chosen);
                    if (problem is not null)
                    {
                        action.IsEnabled = true;
                        context.ShowNotice(NoticeSeverity.Caution, problem);
                    }
                    else
                    {
                        context.Services.Report(NoticeSeverity.Information, "Cooling", "Turned off the scheduled task “" + chosen.Name + "”, so only Soltex sets the coolers.");
                        context.ShowNotice(NoticeSeverity.Success, "“" + chosen.Name + "” is off. Soltex controls the coolers now.");
                    }
                };
            }
            string heading = conflict.Kind == ConflictKind.ScheduledTask ? "Another program sets your coolers" : conflict.Name + " is running";
            Border row = Row(heading, conflict.Detail, action);
            row.Tag = conflict.Id;
            conflictRows.Children.Add(row);
        }
        if (conflicts.Count > 0) conflictRows.Children.Add(new Border { Height = 12 });
    }

    private void ShowProblems(IReadOnlyList<CoolingProblem> problems)
    {
        string[] messages = [.. problems.Select(p => p.Message)];
        if (problemRows.Children.OfType<Border>().Select(b => b.Tag as string).SequenceEqual(messages)) return;
        problemRows.Children.Clear();
        foreach (CoolingProblem problem in problems)
        {
            TextBlock text = new() { Text = problem.Message, TextWrapping = TextWrapping.Wrap, Style = (Style)FindResource("Shell.Body") };
            Border bar = new()
            {
                Style = (Style)FindResource("Shell.InfoBar"),
                Child = text,
                Tag = problem.Message,
                Margin = new Thickness(0, 0, 0, 8)
            };
            bar.SetResourceReference(Border.BackgroundProperty, problem.Severity == ProblemSeverity.Critical ? "Studio.CriticalSurfaceBrush" : "Studio.CautionSurfaceBrush");
            AutomationProperties.SetLiveSetting(bar, AutomationLiveSetting.Assertive);
            problemRows.Children.Add(bar);
        }
    }

    /// <summary>Saves a change and hands it to the cooling service; when the file can't be written, shows the saved state again.</summary>
    private void Update(Func<CoolingSettings, CoolingSettings> change)
    {
        if (loading) return;
        if (!PageSettings.TrySave(context, s => s with { Cooling = change(s.Cooling).Normalize() })) RefreshSettings();
    }

    /// <summary>Made-up readings for render captures: both NZXT devices at idle and an idle graphics card.</summary>
    internal static CoolingSnapshot PreviewSnapshot(CoolingSettings settings) => new(
        DateTimeOffset.UnixEpoch,
        new KrakenReading(KrakenCooler.Name, "2.0", 30.8, 1960, 50, 690, 25, settings.ControlKraken ? ControlState.Following : ControlState.Off),
        new FanControllerReading(FanController.Name, "1.7", [new FanReading(1, FanKind.Pwm, 575, 25), new FanReading(2, FanKind.Pwm, 579, 25), new FanReading(3, FanKind.None, 0, 25)],
            settings.ControlCaseFans ? ControlState.Following : ControlState.Off, 30.8),
        new GraphicsCardReading("NVIDIA GeForce RTX 4090", 38, 0, 0),
        [],
        [],
        true,
        new BoardView(HelperState.Running, new BoardReading(
            new BoardSample("ASUS Z790 GAMING WIFI7", "Nuvoton NCT6798D", 41,
                [new BoardHeader("fan1", "CPU Fan", 1020, 35, true, false, settings.ControlBoardFans), new BoardHeader("fan2", "Chassis Fan #1", 760, 30, true, false, settings.ControlBoardFans)]),
            settings.ControlBoardFans, false, AppVersion, [])));

    private StackPanel Section(string title, string? credit, bool first = false)
    {
        StackPanel heading = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(2, first ? 0 : 18, 0, 8) };
        heading.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("Shell.CardTitle"), VerticalAlignment = VerticalAlignment.Bottom });
        if (credit is not null)
            heading.Children.Add(new TextBlock { Text = credit, Style = (Style)FindResource("Shell.Secondary"), FontSize = 12, Margin = new Thickness(10, 0, 0, 2), VerticalAlignment = VerticalAlignment.Bottom });
        return heading;
    }

    private CheckBox Switch(string name)
    {
        CheckBox toggle = new() { Style = (Style)FindResource("Studio.Switch"), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, name);
        return toggle;
    }

    private static TextBlock Value() => new() { VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };

    private static TextBlock Note() => new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0), Visibility = Visibility.Collapsed };

    private Border Row(string title, string? description, FrameworkElement? control, TextBlock? note = null) =>
        Row(new TextBlock { Text = title }, description, control, note);

    /// <summary>A Studio row: title, an optional line under it and a status note, with the control on the right (below on a narrow page).</summary>
    private Border Row(TextBlock title, string? description, FrameworkElement? control, TextBlock? note = null)
    {
        ResponsiveRow layout = new() { MinPrimaryWidth = 160, Spacing = 16 };
        StackPanel text = new() { VerticalAlignment = VerticalAlignment.Center };
        title.Style = (Style)FindResource("Shell.Body");
        title.TextWrapping = TextWrapping.Wrap;
        text.Children.Add(title);
        if (description is not null)
            text.Children.Add(new TextBlock { Text = description, Style = (Style)FindResource("Shell.Secondary"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        if (note is not null)
        {
            note.Style = (Style)FindResource("Shell.Secondary");
            text.Children.Add(note);
        }
        layout.Children.Add(text);
        if (control is TextBlock value) value.Style ??= (Style)FindResource("Shell.Body");
        if (control is not null)
        {
            if (description is not null && control is Control input && AutomationProperties.GetHelpText(input).Length == 0) AutomationProperties.SetHelpText(input, description);
            layout.Children.Add(control);
        }
        return new Border { Style = (Style)FindResource("Studio.Row"), Child = layout };
    }
}
