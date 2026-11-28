using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Soltex.App.Controls;
using Soltex.App.Pages;
using Soltex.App.Settings;
using Soltex.App.Shell;
using Soltex.Cooling;
using Soltex.Cooling.Board;
using Soltex.Cooling.Tests;
using static Soltex.App.Tests.DesktopChecks;
using static Soltex.App.Tests.Program;

namespace Soltex.App.Tests;

/// <summary>The Cooling page over byte-level fake coolers: readings, the offer to turn another program off, switches and curves.</summary>
internal static class CoolingChecks
{
    /// <summary>A cooling service over fake devices, stepped by hand from the test.</summary>
    private sealed class Coolers
    {
        public FakeKraken Kraken { get; } = new();
        public FakeFanController Fans { get; } = new();
        public FakeGraphics Graphics { get; } = new();
        public FakeConflicts Conflicts { get; } = new();
        public ManualTime Time { get; } = new();
        public CoolingService? Service { get; private set; }
        public bool Empty { get; init; }
        public FakeBoard Board { get; } = new();
        public FakeBoardLink? Link { get; private set; }

        public CoolingService Create()
        {
            Link = new FakeBoardLink(new BoardController(Board, CoolingPage.AppVersion, Time)) { State = HelperState.NotInstalled };
            return Service = new CoolingService(Empty ? new FakeBus() : new FakeBus(Kraken, Fans), Graphics, Conflicts, Time, Link);
        }

        public void Step()
        {
            Time.Advance(TimeSpan.FromSeconds(2));
            Thread.Sleep(40);
            Task.Run(() => Service!.StepAsync(CancellationToken.None)).GetAwaiter().GetResult();
        }
    }

    public static void PageShowsReadingsAndSearches()
    {
        CommandIndex index = new();
        index.Replace(StaticSearch.For(Destination.Cooling));
        True(index.Find("fan curve") is [{ Anchor: "curves" }, ..], "\"fan curve\" must find the curves.");
        True(index.Find("kraken") is [{ Anchor: "kraken" }, ..], "\"kraken\" must find the Kraken.");
        True(index.Find("loud") is [{ Destination: Destination.Cooling }, ..], "\"loud\" must find the Cooling page.");
        True(ShellWindow.PrimaryPages.Any(p => p.Destination == Destination.Cooling), "Cooling is not in the navigation.");

        Coolers coolers = new();
        using PageShell shell = new(coolingFactory: coolers.Create);
        CoolingPage page = shell.Open<CoolingPage>(Destination.Cooling);
        True(coolers.Service!.Watching, "An open Cooling page must have the service read the devices.");
        coolers.Step();
        page.ShowSnapshot(coolers.Service.Snapshot);
        Pump();
        True(page.CoolantValue.Text == 30.8.ToString("0.0", CultureInfo.CurrentCulture) + " °C", "Coolant shows " + page.CoolantValue.Text);
        True(page.PumpValue.Text == CoolingPage.Speed(70 * 39, 70), "Pump shows " + page.PumpValue.Text);
        True(page.FanValue(2).Text == "No fan", "An empty fan header must say so.");
        True(page.KrakenNote.Visibility == Visibility.Collapsed, "With control off there is no status line.");
        True(coolers.Kraken.Changes().Length == 0 && coolers.Fans.Changes().Length == 0, "An open page with control off must only read.");
        True(page.Editor.CurrentTemperature is { } now && Math.Abs(now - 30.8) < 0.01, "The curve does not mark the coolant temperature.");

        shell.Window.Navigate(Destination.Settings);
        Pump();
        True(!coolers.Service.Watching, "A hidden Cooling page must stop the readings it asked for.");
    }

    public static void PageSaysWhenNothingIsFound()
    {
        Coolers coolers = new() { Empty = true };
        using PageShell shell = new(coolingFactory: coolers.Create);
        CoolingPage page = shell.Open<CoolingPage>(Destination.Cooling);
        True(Descendants(page).OfType<TextBlock>().Any(t => t.Text == "Looking…" && t.IsVisible), "Before the first read the page says it is looking.");
        coolers.Step();
        page.ShowSnapshot(coolers.Service!.Snapshot);
        Pump();
        True(Descendants(page).OfType<TextBlock>().Any(t => t.Text == "No Kraken found" && t.IsVisible), "A missing Kraken is not explained.");
        True(Descendants(page).OfType<TextBlock>().Any(t => t.Text == "No fan controller found" && t.IsVisible), "A missing fan controller is not explained.");
        True(!page.KrakenSwitch.IsVisible && !page.CaseSwitch.IsVisible, "Switches for missing devices are shown.");
    }

    public static void ConflictOfferTurnsTheTaskOff()
    {
        Coolers coolers = new();
        coolers.Conflicts.Items.Add(new CoolingConflict(ConflictKind.ScheduledTask, @"\PCSetup - Quiet fan curves", "PCSetup - Quiet fan curves",
            "The scheduled task “PCSetup - Quiet fan curves” runs liquidctl, which sets the same devices."));
        using PageShell shell = new(s => s with { Cooling = s.Cooling with { ControlKraken = true } }, coolingFactory: coolers.Create);
        CoolingPage page = shell.Open<CoolingPage>(Destination.Cooling);
        coolers.Step();
        page.ShowSnapshot(coolers.Service!.Snapshot);
        Pump();
        True(coolers.Kraken.Changes().Length == 0, "Soltex wrote to the Kraken while another program sets it.");
        True(page.KrakenNote.Text.StartsWith("Waiting", StringComparison.Ordinal), "The Kraken row does not say it is waiting: " + page.KrakenNote.Text);
        Button turnOff = Descendants(page.ConflictRows).OfType<Button>().Single();
        True(AutomationProperties.GetName(turnOff) == "Turn off PCSetup - Quiet fan curves", "The button does not name the task.");
        True(Descendants(page.ConflictRows).OfType<TextBlock>().Any(t => t.Text.Contains("runs liquidctl", StringComparison.Ordinal)), "The offer does not say why.");

        Invoke(turnOff);
        WaitFor(() => coolers.Conflicts.Items.Count == 0 && shell.Services.Notices.Any(n => n.Area == "Cooling"), 10);
        True(coolers.Conflicts.Items.Count == 0, "Turn it off did not turn the task off.");
        True(shell.Services.Notices.Any(n => n.Message.Contains("PCSetup - Quiet fan curves", StringComparison.Ordinal)), "Turning the task off was not recorded.");
        coolers.Step();
        page.ShowSnapshot(coolers.Service.Snapshot);
        Pump();
        True(page.ConflictRows.Children.Count == 0, "The offer stays after the task is off.");
        True(coolers.Kraken.WritesOf(0x72).Length == 2, "Soltex did not store its curves once the task was off.");
        True(page.KrakenNote.Text == "Following your curves.", "The Kraken row does not say it follows the curves: " + page.KrakenNote.Text);
        True(coolers.Kraken.Violations.Count == 0, string.Join(" ", coolers.Kraken.Violations));
    }

    public static void SwitchesPresetsAndCurvesSave()
    {
        Coolers coolers = new();
        using PageShell shell = new(coolingFactory: coolers.Create);
        CoolingPage page = shell.Open<CoolingPage>(Destination.Cooling);
        coolers.Step();
        page.ShowSnapshot(coolers.Service!.Snapshot);
        Pump();

        ToggleThroughAutomation(page.KrakenSwitch);
        Pump();
        True(shell.Services.Settings.Current.Cooling.ControlKraken && coolers.Service.Settings.ControlKraken, "The Kraken switch was not saved and handed to the service.");

        page.PresetBox.SelectedIndex = (int)CoolingPreset.Balanced;
        Pump();
        CoolingSettings saved = shell.Services.Settings.Current.Cooling;
        True(saved.Preset == CoolingPreset.Balanced && saved.PumpCurve.Equals(CoolingPresets.For(CoolingPreset.Balanced, CoolingTarget.Pump, CurveSource.Coolant)),
            "Choosing Balanced did not set its curves.");

        page.CurveTabs.SelectedIndex = 1;
        Pump();
        True(page.Editor.Curve.Equals(saved.RadiatorCurve), "The radiator fan tab does not show the radiator fan curve.");
        FanCurveEditor editor = page.Editor;
        editor.Focus();
        Press(editor, Key.D2); // Balanced radiator fans: 25 °C 25%, below 30 °C 30%, so it can rise
        Press(editor, Key.Up);
        saved = shell.Services.Settings.Current.Cooling;
        True(saved.Preset == CoolingPreset.Custom && saved.RadiatorCurve.Points[1].Duty == 26, "A key edit was not saved as a custom curve.");
        for (int i = 0; i < 10; i++) Press(editor, Key.Down, ModifierKeys.Shift);
        True(shell.Services.Settings.Current.Cooling.RadiatorCurve.Points[1].Duty == CoolingLimits.FanMinimum, "A fan curve went below the minimum.");
        True(!editor.Move(editor.Points.Count - 1, 30, 40), "The full-speed point moved.");
        int count = editor.Points.Count;
        Press(editor, Key.Insert);
        True(editor.Points.Count == count + 1 && shell.Services.Settings.Current.Cooling.RadiatorCurve.Points.Count == count + 1, "Insert did not add and save a point.");
        Press(editor, Key.Delete);
        True(editor.Points.Count == count, "Delete did not remove the point.");

        page.CurveTabs.SelectedIndex = 0;
        Pump();
        page.Editor.Focus();
        Press(page.Editor, Key.D1);
        for (int i = 0; i < 20; i++) Press(page.Editor, Key.Down, ModifierKeys.Shift);
        True(shell.Services.Settings.Current.Cooling.PumpCurve.Points.All(p => p.Duty >= CoolingLimits.PumpMinimum), "The pump curve went below the pump minimum.");

        page.SourceBox.SelectedIndex = 1;
        Pump();
        True(shell.Services.Settings.Current.Cooling.CaseSource == CurveSource.GraphicsCard, "The case fan source was not saved.");
        page.CurveTabs.SelectedIndex = 2;
        Pump();
        True(page.Editor.Points[^1].Temperature == CurveRange.GraphicsCard.FullSpeed, "The case fan curve does not use the graphics card range.");

        coolers.Step();
        True(coolers.Kraken.WritesOf(0x72).Length == 2, "The Kraken did not get the edited curves.");
        True(coolers.Kraken.Violations.Count == 0 && coolers.Fans.Violations.Count == 0, "An unsafe report reached a device.");
    }

    /// <summary>Installs and removes nothing; says what happened.</summary>
    private sealed class FakeHelperSetup(Coolers coolers) : ICoolingHelperSetup
    {
        public string? Answer { get; set; }
        public int Installs { get; private set; }
        public int Removals { get; private set; }
        public bool Available => true;

        public Task<string?> InstallAsync()
        {
            Installs++;
            if (Answer is null) coolers.Link!.State = HelperState.Running;
            return Task.FromResult(Answer);
        }

        public Task<string?> RemoveAsync()
        {
            Removals++;
            coolers.Link!.State = HelperState.NotInstalled;
            return Task.FromResult<string?>(null);
        }
    }

    public static void MotherboardFansInstallTheHelperFirst()
    {
        Coolers coolers = new();
        using PageShell shell = new(coolingFactory: coolers.Create);
        FakeHelperSetup setup = new(coolers) { Answer = "Windows didn't get permission, so nothing changed." };
        shell.Services.CoolingHelper = setup;
        CoolingPage page = shell.Open<CoolingPage>(Destination.Cooling);
        coolers.Step();
        page.ShowSnapshot(coolers.Service!.Snapshot);
        Pump();
        CheckBox boardSwitch = Descendants(page).OfType<CheckBox>().Single(c => AutomationProperties.GetName(c) == "Control motherboard fans");
        Button install = Descendants(page).OfType<Button>().Single(b => b.Content as string == "Install helper");
        True(install.IsVisible, "With no helper, the page does not offer to install it.");

        // Declined permission: nothing is saved and the switch goes back off.
        ToggleThroughAutomation(boardSwitch);
        WaitFor(() => setup.Installs == 1 && boardSwitch.IsChecked == false, 5);
        True(setup.Installs == 1 && boardSwitch.IsChecked == false && !shell.Services.Settings.Current.Cooling.ControlBoardFans, "A declined install turned motherboard control on.");

        setup.Answer = null;
        ToggleThroughAutomation(boardSwitch);
        WaitFor(() => shell.Services.Settings.Current.Cooling.ControlBoardFans, 5);
        True(setup.Installs == 2 && shell.Services.Settings.Current.Cooling.ControlBoardFans, "Installing the helper did not turn motherboard control on.");
        coolers.Step();
        page.ShowSnapshot(coolers.Service.Snapshot);
        Pump();
        True(coolers.Link!.Configures == 1 && coolers.Board.Duty.ContainsKey("cpu"), "The helper was not given the curve.");
        True(Descendants(page).OfType<TextBlock>().Any(t => t.Text == "CPU Fan" && t.IsVisible), "The motherboard headers are not listed.");
        True(!Descendants(page).OfType<TextBlock>().Any(t => t.Text == "Chassis Fan #2"), "A header with no fan is listed.");
        True(Descendants(page).OfType<TextBlock>().Any(t => t.Text == "Running." && t.IsVisible), "The helper's state is not shown.");
        page.CurveTabs.SelectedIndex = 3;
        Pump();
        True(page.Editor.Points[^1].Temperature == CurveRange.Processor.FullSpeed, "The motherboard curve does not use the processor range.");

        // A board whose headers have no fan says so instead of looking idle.
        foreach (int i in Enumerable.Range(0, coolers.Board.Headers.Count)) coolers.Board.Headers[i] = coolers.Board.Headers[i] with { Rpm = 0 };
        page.ShowSnapshot(coolers.Service.Snapshot with
        {
            Board = new BoardView(HelperState.Running, coolers.Service.Snapshot.Board!.Reading! with
            {
                Sample = coolers.Board.Read()
            })
        });
        Pump();
        True(Descendants(page).OfType<TextBlock>().Any(t => t.Text.StartsWith("No fan is turning", StringComparison.Ordinal) && t.IsVisible), "A board with no fans on its headers is not explained.");

        Button remove = Descendants(page).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Remove the cooling helper");
        Invoke(remove);
        WaitFor(() => setup.Removals == 1 && !shell.Services.Settings.Current.Cooling.ControlBoardFans, 5);
        True(setup.Removals == 1 && !shell.Services.Settings.Current.Cooling.ControlBoardFans, "Removing the helper did not turn motherboard control off.");
        True(coolers.Board.Violations.Count == 0, string.Join(" ", coolers.Board.Violations));
    }

    public static void CurveClickSelectsAndDragMoves()
    {
        Coolers coolers = new();
        using PageShell shell = new(coolingFactory: coolers.Create);
        CoolingPage page = shell.Open<CoolingPage>(Destination.Cooling);
        page.CurveTabs.SelectedIndex = 1;
        Pump();
        FanCurveEditor editor = page.Editor;
        CoolingSettings before = shell.Services.Settings.Current.Cooling;
        int saves = 0;
        editor.EditCompleted += (_, _) => saves++;
        Point center = editor.PointAt(1);
        // A press a little off the point's centre, with the hand moving a pixel or two: a click, nothing moves.
        Point press = center + new Vector(3, -3);
        editor.BeginDrag(1, press);
        editor.DragTo(press + new Vector(2, 1));
        editor.EndDrag();
        Pump();
        True(saves == 0 && shell.Services.Settings.Current.Cooling.Equals(before) && editor.Points[1] == before.RadiatorCurve.Points[1],
            "A click moved the point it selected.");
        // A real drag moves the point by the pointer's travel, not to the pointer.
        editor.BeginDrag(1, press);
        editor.DragTo(press + new Vector(0, -40));
        editor.EndDrag();
        Pump();
        True(saves == 1 && editor.Points[1].Duty > before.RadiatorCurve.Points[1].Duty && editor.Points[1].Temperature == before.RadiatorCurve.Points[1].Temperature,
            "A drag up did not raise the point (and only that).");
        True(shell.Services.Settings.Current.Cooling.RadiatorCurve.Points[1] == editor.Points[1], "The drag was not saved.");
    }

    private static void Press(UIElement target, Key key, ModifierKeys modifiers = ModifierKeys.None)
    {
        // Keyboard.Modifiers reads the real keyboard, so Shift steps are pressed as five plain steps.
        int times = modifiers.HasFlag(ModifierKeys.Shift) && key is Key.Up or Key.Down or Key.Left or Key.Right ? 5 : 1;
        PresentationSource source = PresentationSource.FromVisual(target) ?? throw new InvalidOperationException("The control is not shown.");
        for (int i = 0; i < times; i++)
            target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
        Pump();
    }
}
