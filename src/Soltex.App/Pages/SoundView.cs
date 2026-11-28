using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Soltex.Audio;
using Soltex.Audio.UI;

namespace Soltex.App.Pages;

/// <summary>
/// The first thing on the Audio page: where sound plays and which microphone apps hear, each one list of the devices that
/// are connected, as in the Windows volume flyout. Picking a device makes it the Windows default at once (for apps,
/// media and calls); when Soltex's own channels are running they move with it. Volume, mute and a live level for both.
/// </summary>
public sealed class SoundView : UserControl, IAsyncDisposable
{
    /// <summary>
    /// SteelSeries Sonar, when it is installed. While Windows plays through Sonar's virtual devices, the device a person
    /// means is the one Sonar plays on (and the microphone Sonar listens to), so the choice changes Sonar, not Windows.
    /// </summary>
    public interface ISonarRouting
    {
        /// <summary>Connects to Sonar if needed; true when its output and microphone can be chosen.</summary>
        Task<bool> ConnectAsync();
        string? OutputId { get; }
        string? MicrophoneId { get; }
        Task<string?> SelectOutputAsync(string id);
        Task<string?> SelectMicrophoneAsync(string id);
    }

    /// <summary>A device as the lists show it.</summary>
    public sealed record DeviceChoice(string Id, string Name, string Glyph)
    {
        public override string ToString() => Name;
    }

    private readonly StackPanel root = new();
    private readonly ComboBox output = Choice("Play sound on"), input = Choice("Microphone");
    private readonly Slider outputVolume = Volume("Output volume"), inputVolume = Volume("Microphone level");
    private readonly ToggleButton outputMute = MuteButton("Mute output"), inputMute = MuteButton("Mute microphone");
    private readonly ProgressBar outputMeter = Meter("Output level"), inputMeter = Meter("Microphone level meter");
    private readonly TextBlock outputVolumeText = Readout(), inputVolumeText = Readout();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 6, 0, 0), Visibility = Visibility.Collapsed };
    private readonly DispatcherTimer meters = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly DispatcherTimer volumeDelay = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly TextBlock outputRoute = RouteNote(), inputRoute = RouteNote();
    private AudioDeviceService? devices;
    private AudioDeviceSnapshot? snapshot;
    private bool loading, active, reading, disposed, outputThroughSonar, inputThroughSonar, sonarReady;

    public SoundView()
    {
        Content = root;
        AutomationProperties.SetName(this, "Sound");
        status.SetResourceReference(StyleProperty, "Shell.Secondary");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);

        root.Children.Add(Heading("Output", "Where you hear everything."));
        root.Children.Add(Row("", "Play sound on", "Headphones, speakers or a monitor. Every app follows it unless you gave the app its own output.", output));
        root.Children.Add(Row("", "Volume", null, VolumeControls(outputVolume, outputVolumeText, outputMute, outputMeter)));
        root.Children.Add(outputRoute);
        root.Children.Add(Heading("Input", "The microphone apps hear."));
        root.Children.Add(Row("", "Microphone", "Apps that use the Windows default microphone hear this one. Voice apps with their own choice, such as Discord, keep it.", input));
        root.Children.Add(Row("", "Level", null, VolumeControls(inputVolume, inputVolumeText, inputMute, inputMeter)));
        root.Children.Add(inputRoute);
        root.Children.Add(status);

        Button apps = new() { Content = "Volume and output for each app", Margin = new Thickness(0, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        apps.SetResourceReference(StyleProperty, "Studio.SecondaryButton");
        apps.Click += (_, _) => AppsRequested?.Invoke(this, EventArgs.Empty);
        root.Children.Add(apps);

        output.SelectionChanged += async (_, _) => await ChooseAsync(output, AudioEndpointDirection.Render);
        input.SelectionChanged += async (_, _) => await ChooseAsync(input, AudioEndpointDirection.Capture);
        outputVolume.ValueChanged += (_, e) => { outputVolumeText.Text = Percent(e.NewValue); QueueVolume(); };
        inputVolume.ValueChanged += (_, e) => { inputVolumeText.Text = Percent(e.NewValue); QueueVolume(); };
        outputMute.Click += async (_, _) => await MuteAsync(output, outputMute);
        inputMute.Click += async (_, _) => await MuteAsync(input, inputMute);
        meters.Tick += async (_, _) => await ReadMetersAsync();
        volumeDelay.Tick += async (_, _) => { volumeDelay.Stop(); await SaveVolumesAsync(); };
        IsVisibleChanged += (_, _) => UpdateMeters();
    }

    /// <summary>"Volume and output for each app" was pressed.</summary>
    public event EventHandler? AppsRequested;

    /// <summary>
    /// After the Windows output changes, moves Soltex's running playback channels to the same device (null when no
    /// channel is set up). Returns why it could not, or null.
    /// </summary>
    public Func<string, Task<string?>>? MoveChannels { get; set; }

    /// <summary>Sonar's routing, when Sonar is installed (null otherwise).</summary>
    public ISonarRouting? Sonar { get; set; }

    public ComboBox OutputChoice => output;
    public ComboBox InputChoice => input;

    /// <summary>True while the Sound tab is shown: devices are read and meters run.</summary>
    public bool Active
    {
        get => active;
        set
        {
            if (active == value) return;
            active = value;
            if (active) _ = StartAsync();
            UpdateMeters();
        }
    }

    /// <summary>Shows made-up devices for a render capture or a layout check; Windows is never contacted.</summary>
    public void ShowPreview()
    {
        loading = true;
        try
        {
            Fill(output, [new("headset", "Headphones (Wireless Gaming Headset)", ""), new("speakers", "Speakers (Onboard Audio)", ""),
                new("monitor", "27-inch Gaming Monitor (High Definition Audio)", "")], "headset");
            Fill(input, [new("mic", "Microphone (Studio USB Audio Interface)", ""), new("headset-mic", "Headset Microphone", "")], "mic");
            outputVolume.Value = 62; inputVolume.Value = 80;
            outputMeter.Value = 0.55; inputMeter.Value = 0.35;
        }
        finally { loading = false; }
    }

    private async Task StartAsync()
    {
        if (disposed || AudioPreview.Enabled) return;
        if (devices is null)
        {
            devices = new AudioDeviceService();
            devices.SnapshotChanged += (_, latest) => Dispatcher.InvokeAsync(() => Show(latest));
            await devices.SetNotificationsEnabledAsync(true);
        }
        AudioDeviceSnapshot latest = await devices.GetSnapshotAsync();
        string? render = NameOf(latest, DefaultId(latest, AudioEndpointDirection.Render)), capture = NameOf(latest, DefaultId(latest, AudioEndpointDirection.Capture));
        sonarReady = Sonar is { } sonar && (IsSonar(render) || IsSonar(capture)) && await sonar.ConnectAsync();
        Show(latest);
    }

    /// <summary>For tests: whether Sonar answered (normally found out when the tab opens).</summary>
    internal bool SonarConnected { set => sonarReady = value; }

    internal TextBlock OutputRouteNote => outputRoute;
    internal TextBlock InputRouteNote => inputRoute;

    internal void Show(AudioDeviceSnapshot latest)
    {
        if (disposed) return;
        snapshot = latest;
        loading = true;
        try
        {
            string? render = DefaultId(latest, AudioEndpointDirection.Render), capture = DefaultId(latest, AudioEndpointDirection.Capture);
            outputThroughSonar = sonarReady && IsSonar(NameOf(latest, render));
            inputThroughSonar = sonarReady && IsSonar(NameOf(latest, capture));
            Fill(output, Choices(latest, AudioEndpointDirection.Render), outputThroughSonar ? Sonar!.OutputId : render);
            Fill(input, Choices(latest, AudioEndpointDirection.Capture), inputThroughSonar ? Sonar!.MicrophoneId : capture);
            ShowRoute(outputRoute, outputThroughSonar, NameOf(latest, render), "plays through", "Pick a device to play on it directly.");
            ShowRoute(inputRoute, inputThroughSonar, NameOf(latest, capture), "hears", "Pick a microphone to use it directly.");
            ShowVolume(Selected(output), outputVolume, outputVolumeText, outputMute);
            ShowVolume(Selected(input), inputVolume, inputVolumeText, inputMute);
        }
        finally { loading = false; }
    }

    /// <summary>
    /// A line under the card when the Windows default is not a device in the list: Sonar (whose own output or microphone
    /// the list then shows and changes), or another virtual device such as a cable.
    /// </summary>
    private static void ShowRoute(TextBlock note, bool throughSonar, string? defaultName, string verb, string direct)
    {
        if (throughSonar) note.Text = "Through SteelSeries Sonar: Windows " + verb + " Sonar, and Sonar uses the device above.";
        else if (defaultName is not null && IsVirtual(defaultName)) note.Text = "Windows " + verb + " " + defaultName + ". " + direct;
        else note.Text = "";
        note.Visibility = note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string? NameOf(AudioDeviceSnapshot snapshot, string? id) =>
        id is null ? null : snapshot.Endpoints.FirstOrDefault(e => string.Equals(e.EndpointId, id, StringComparison.OrdinalIgnoreCase))?.FullName;

    internal static bool IsSonar(string? name) => name?.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Devices that are software, not something you listen on or speak into: Sonar's channels, virtual cables. They stay
    /// out of the lists; a person picking "my headphones" never means one of them.
    /// </summary>
    internal static bool IsVirtual(string name) =>
        IsSonar(name) || name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || name.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("CABLE", StringComparison.OrdinalIgnoreCase);

    /// <summary>Connected physical devices only, by the name Windows shows, with an icon for what kind of device it is.</summary>
    internal static IReadOnlyList<DeviceChoice> Choices(AudioDeviceSnapshot snapshot, AudioEndpointDirection direction) =>
        [.. snapshot.Endpoints.Where(e => e.Direction == direction && e.State == AudioEndpointState.Active && !IsVirtual(e.FullName))
            .OrderBy(e => e.FullName, StringComparer.CurrentCultureIgnoreCase)
            .Select(e => new DeviceChoice(e.EndpointId, e.FullName, GlyphFor(e.FullName, direction)))];

    internal static string? DefaultId(AudioDeviceSnapshot snapshot, AudioEndpointDirection direction) =>
        snapshot.Defaults.FirstOrDefault(d => d.Direction == direction && d.Role == AudioDeviceRole.Multimedia)?.EndpointId
        ?? snapshot.Defaults.FirstOrDefault(d => d.Direction == direction)?.EndpointId;

    internal static string GlyphFor(string name, AudioEndpointDirection direction)
    {
        if (direction == AudioEndpointDirection.Capture) return "";
        string n = name.ToLowerInvariant();
        if (n.Contains("headphone") || n.Contains("headset") || n.Contains("earphone") || n.Contains("earbud") || n.Contains("buds") || n.Contains("airpods")) return "";
        if (n.Contains("monitor") || n.Contains("display") || n.Contains("tv") || n.Contains("nvidia") || n.Contains("hdmi")) return "";
        return "";
    }

    private static void Fill(ComboBox list, IReadOnlyList<DeviceChoice> choices, string? selectedId)
    {
        if (list.ItemsSource is not IReadOnlyList<DeviceChoice> current || !current.SequenceEqual(choices)) list.ItemsSource = choices;
        DeviceChoice? selected = choices.FirstOrDefault(c => string.Equals(c.Id, selectedId, StringComparison.OrdinalIgnoreCase));
        list.SelectedItem = selected;
        list.ToolTip = selected?.Name;
        list.IsEnabled = choices.Count > 0;
    }

    private void ShowVolume(DeviceChoice? device, Slider slider, TextBlock text, ToggleButton mute)
    {
        AudioEndpoint? endpoint = device is null ? null : snapshot?.Endpoints.FirstOrDefault(e => e.EndpointId == device.Id);
        slider.IsEnabled = mute.IsEnabled = endpoint?.VolumeScalar is not null;
        if (endpoint?.VolumeScalar is { } scalar) slider.Value = Math.Round(scalar * 100);
        text.Text = Percent(slider.Value);
        mute.IsChecked = endpoint?.IsMuted == true;
        ShowMute(mute);
    }

    private static DeviceChoice? Selected(ComboBox list) => list.SelectedItem as DeviceChoice;

    private async Task ChooseAsync(ComboBox list, AudioEndpointDirection direction)
    {
        if (loading || devices is null || Selected(list) is not { } device) return;
        list.ToolTip = device.Name;
        bool render = direction == AudioEndpointDirection.Render;
        string? problem;
        if (render ? outputThroughSonar : inputThroughSonar)
            problem = render ? await Sonar!.SelectOutputAsync(device.Id) : await Sonar!.SelectMicrophoneAsync(device.Id);
        else
        {
            problem = await devices.SetDefaultAsync(direction, device.Id);
            if (problem is null && render && MoveChannels is { } move) problem = await move(device.Id);
        }
        Say(problem is null ? (render ? "Sound now plays on " : "Apps now hear ") + device.Name + "." : problem);
        Show(await devices.GetSnapshotAsync());
    }

    private void QueueVolume()
    {
        if (loading) return;
        volumeDelay.Stop();
        volumeDelay.Start();
    }

    private async Task SaveVolumesAsync()
    {
        if (devices is null) return;
        if (Selected(output) is { } o) await devices.SetVolumeAsync(o.Id, outputVolume.Value / 100);
        if (Selected(input) is { } i) await devices.SetVolumeAsync(i.Id, inputVolume.Value / 100);
    }

    private async Task MuteAsync(ComboBox list, ToggleButton mute)
    {
        if (devices is null || Selected(list) is not { } device) return;
        AudioControlResult result = await devices.SetMuteAsync(device.Id, mute.IsChecked == true);
        ShowMute(mute);
        if (result.Error is { } error) Say(error);
    }

    /// <summary>A speaker while sound is on, a crossed-out speaker while muted (the button's state, also for screen readers).</summary>
    private static void ShowMute(ToggleButton mute)
    {
        bool muted = mute.IsChecked == true;
        mute.Content = muted ? "" : "";
        AutomationProperties.SetItemStatus(mute, muted ? "Muted" : "On");
    }

    private void UpdateMeters()
    {
        if (active && IsVisible && !disposed && !AudioPreview.Enabled) meters.Start();
        else meters.Stop();
    }

    private async Task ReadMetersAsync()
    {
        if (reading || devices is null) return;
        reading = true;
        try
        {
            string[] ids = [.. new[] { Selected(output)?.Id, Selected(input)?.Id }.OfType<string>()];
            if (ids.Length == 0) return;
            IReadOnlyList<AudioPeakResult> peaks = await devices.ReadPeaksAsync(ids);
            foreach (AudioPeakResult peak in peaks)
            {
                double position = MicrophonePath.MeterPosition(peak.Peak);
                if (peak.EndpointId == Selected(output)?.Id) outputMeter.Value = position;
                if (peak.EndpointId == Selected(input)?.Id) inputMeter.Value = position;
            }
        }
        finally { reading = false; }
    }

    private void Say(string text)
    {
        status.Text = text;
        status.Visibility = Visibility.Visible;
    }

    // ---- building blocks ----

    private static ComboBox Choice(string name)
    {
        ComboBox list = new() { MinWidth = 220, MaxWidth = 320, VerticalAlignment = VerticalAlignment.Center, ItemTemplate = DeviceTemplate() };
        AutomationProperties.SetName(list, name);
        return list;
    }

    /// <summary>An icon and the device name, trimmed in the closed box (the tooltip and the open list show all of it).</summary>
    private static DataTemplate DeviceTemplate()
    {
        // A dock panel gives the name the rest of the width, so a long name is trimmed with "…" instead of cut off.
        FrameworkElementFactory panel = new(typeof(DockPanel));
        FrameworkElementFactory icon = new(typeof(TextBlock));
        icon.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(DeviceChoice.Glyph)));
        icon.SetValue(TextBlock.FontFamilyProperty, new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"));
        icon.SetValue(TextBlock.FontSizeProperty, 15.0);
        icon.SetValue(TextBlock.MarginProperty, new Thickness(0, 1, 10, 0));
        icon.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        icon.SetValue(DockPanel.DockProperty, Dock.Left);
        FrameworkElementFactory name = new(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(DeviceChoice.Name)));
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        name.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        panel.AppendChild(icon);
        panel.AppendChild(name);
        DataTemplate template = new() { VisualTree = panel };
        template.Seal();
        return template;
    }

    private static Slider Volume(string name)
    {
        Slider slider = new() { Minimum = 0, Maximum = 100, SmallChange = 1, LargeChange = 10, Width = 186, VerticalAlignment = VerticalAlignment.Center, IsMoveToPointEnabled = true };
        AutomationProperties.SetName(slider, name);
        return slider;
    }

    private static ToggleButton MuteButton(string name)
    {
        ToggleButton button = new() { Content = "", Width = 36, Height = 32, Padding = new Thickness(0), FontSize = 14, Margin = new Thickness(0, 0, 10, 0), FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), ToolTip = name };
        AutomationProperties.SetName(button, name);
        return button;
    }

    private static ProgressBar Meter(string name)
    {
        ProgressBar meter = new() { Minimum = 0, Maximum = 1, Height = 4, Width = 186, Margin = new Thickness(46, 6, 52, 0), Focusable = false };
        AutomationProperties.SetName(meter, name);
        return meter;
    }

    private static TextBlock RouteNote()
    {
        TextBlock note = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(2, 0, 0, 0), Visibility = Visibility.Collapsed };
        note.SetResourceReference(StyleProperty, "Shell.Secondary");
        return note;
    }

    private static TextBlock Readout()
    {
        TextBlock text = new() { Width = 44, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        text.SetResourceReference(StyleProperty, "Shell.Secondary");
        return text;
    }

    private static StackPanel VolumeControls(Slider slider, TextBlock readout, ToggleButton mute, ProgressBar meter)
    {
        StackPanel line = new() { Orientation = Orientation.Horizontal, Children = { mute, slider, readout } };
        return new StackPanel { Children = { line, meter } };
    }

    private static string Percent(double value) => value.ToString("0", CultureInfo.InvariantCulture) + "%";

    private StackPanel Heading(string title, string description)
    {
        StackPanel heading = new() { Margin = new Thickness(2, root.Children.Count == 0 ? 0 : 18, 0, 8) };
        TextBlock name = new() { Text = title };
        name.SetResourceReference(StyleProperty, "Shell.CardTitle");
        TextBlock line = new() { Text = description, FontSize = 12, Margin = new Thickness(0, 2, 0, 0) };
        line.SetResourceReference(StyleProperty, "Shell.Secondary");
        heading.Children.Add(name);
        heading.Children.Add(line);
        return heading;
    }

    /// <summary>
    /// Icon, title and description, with the control beside them; in a narrow window or at large text the control moves
    /// below the title instead of squeezing it.
    /// </summary>
    private static Border Row(string glyph, string title, string? description, FrameworkElement control)
    {
        TextBlock icon = new() { Text = glyph, FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 18, Width = 34, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "Studio.TextSecondaryBrush");
        StackPanel text = new() { VerticalAlignment = VerticalAlignment.Center };
        TextBlock name = new() { Text = title, TextWrapping = TextWrapping.Wrap };
        name.SetResourceReference(StyleProperty, "Shell.Body");
        text.Children.Add(name);
        if (description is not null)
        {
            TextBlock line = new() { Text = description, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
            line.SetResourceReference(StyleProperty, "Shell.Secondary");
            text.Children.Add(line);
            AutomationProperties.SetHelpText(control, description);
        }
        DockPanel primary = new() { VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(icon, Dock.Left);
        primary.Children.Add(icon);
        primary.Children.Add(text);
        control.VerticalAlignment = VerticalAlignment.Center;
        // A list takes the room it gets, up to its usual width, so a narrow window or large text never cuts it off.
        control.HorizontalAlignment = control is ComboBox ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        Soltex.Audio.UI.ResponsiveRow layout = new() { MinPrimaryWidth = 200, Spacing = 16, Children = { primary, control } };
        Border row = new() { Child = layout };
        row.SetResourceReference(StyleProperty, "Studio.Row");
        return row;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        meters.Stop();
        volumeDelay.Stop();
        if (devices is not null) await devices.DisposeAsync();
    }
}
