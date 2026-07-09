using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NAudio.Wave;
using OverlayApp.Models;
using OverlayApp.Native;
using OverlayApp.Services;
using Forms = System.Windows.Forms;

namespace OverlayApp;

public partial class MainWindow : Window
{
    public ObservableCollection<ChatMessageVm> Messages { get; } = new();

    private bool _isLocked;
    private Forms.NotifyIcon? _trayIcon;
    private readonly AiService _aiService = new();
    private readonly TranscriptionService _transcriptionService = new();
    private AppSettings _settings = SettingsService.Load();

    private WaveInEvent? _waveIn;
    private MemoryStream? _recordStream;
    private WaveFileWriter? _waveWriter;
    private bool _isRecording;

    private const int HotkeyId = 0x1001;
    private const int HotkeyIdLock = 0x1002;
    private const int HotkeyIdMic = 0x1003;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;

        // Restore last-used size before positioning, so the "pin to top-right" math below
        // uses the size you actually left it at.
        if (_settings.WindowWidth is > 0) Width = _settings.WindowWidth.Value;
        if (_settings.WindowHeight is > 0) Height = _settings.WindowHeight.Value;

        // Cap how big a manual corner/edge resize can grow the window. Without this, dragging
        // a resize handle toward a screen edge lets Windows' snap-to-maximize kick in and the
        // overlay balloons to fill the whole monitor.
        MaxWidth = SystemParameters.WorkArea.Width * 0.9;
        MaxHeight = SystemParameters.WorkArea.Height * 0.9;

        // Belt-and-braces: this is an overlay, it should never actually be in the Maximized
        // state (keyboard shortcut Win+Up, double-click near an edge, snap assist, etc. can all
        // trigger it). If it ever gets there, snap straight back to Normal at the capped size.
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Maximized)
                WindowState = WindowState.Normal;
        };

        var left = SystemParameters.WorkArea.Width - Width - 20;
        Left = left;
        Top = 60;

        ModelInput.Text = _settings.Model;
        ProviderSelect.SelectedIndex = _settings.Provider == "groq" ? 1 : 0;

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        // Hand transparency off to the GPU compositor (DWM) instead of WPF's software
        // AllowsTransparency path — this alone removes most of the drag/stream stutter.
        NativeMethods.EnableHardwareTransparency(this);

        // Real Windows 10/11 acrylic blur-behind, layered on top of the semi-transparent XAML background.
        NativeMethods.EnableAcrylic(this, 160, 20, 23, 32);

        var source = (HwndSource)PresentationSource.FromVisual(this)!;
        source.AddHook(WndProc);
        NativeMethods.Register(this, HotkeyId, NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT, 0x4F /* 'O' */);
        NativeMethods.Register(this, HotkeyIdLock, NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT, 0x4C /* 'L' */);
        NativeMethods.Register(this, HotkeyIdMic, NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT, 0x4D /* 'M' */);

        // Starts UNLOCKED (interactive, not click-through) so drag/resize/typing work immediately
        // without needing Ctrl+Shift+L first. Toggle the lock button whenever you actually want
        // click-through — e.g. to read the overlay while clicking through to a window behind it.
        _isLocked = false;
        LockBtn.Content = "🔒";
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == HotkeyId) { ToggleVisibility(); handled = true; }
            else if (id == HotkeyIdLock) { ToggleLock(); handled = true; }
            else if (id == HotkeyIdMic) { ToggleMicRecording(); handled = true; }
        }
        return IntPtr.Zero;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        SetupTrayIcon();

        var history = ChatHistoryService.Load();
        if (history.Count > 0)
        {
            foreach (var entry in history)
            {
                var role = Enum.TryParse<MessageRole>(entry.Role, out var parsed) ? parsed : MessageRole.Assistant;
                Messages.Add(new ChatMessageVm { Role = role, Text = entry.Text });
            }
            ContentScroll.ScrollToEnd();
        }
        else
        {
            AppendMessage(MessageRole.Assistant, "Overlay ready. Drag from anywhere to move, edges to resize.");
        }
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        NativeMethods.Unregister(this, HotkeyId);
        NativeMethods.Unregister(this, HotkeyIdLock);
        NativeMethods.Unregister(this, HotkeyIdMic);
        _waveIn?.Dispose();
        _trayIcon?.Dispose();

        _settings.WindowWidth = ActualWidth;
        _settings.WindowHeight = ActualHeight;
        SettingsService.Save(_settings);
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Visible = true,
            Text = "Overlay"
        };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Show / Hide", null, (_, _) => ToggleVisibility());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => System.Windows.Application.Current.Shutdown());
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => ToggleVisibility();
    }

    private void ToggleVisibility()
    {
        if (Visibility == Visibility.Visible)
        {
            Hide();
        }
        else
        {
            Show();
            Activate();
        }
    }

    // ── Dragging ─────────────────────────────────────────────────────────
    // Attached to the whole window body (RootBorder), not just the title text, so you can grab
    // the overlay from anywhere and move it. Skips the drag if the click actually landed on an
    // interactive control (button, textbox, combobox, scrollbar) so those still work normally —
    // otherwise DragMove()'s modal loop would swallow the click before it reaches the control.
    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isLocked || e.ButtonState != MouseButtonState.Pressed) return;
        if (IsInteractiveElement(e.OriginalSource as DependencyObject)) return;
        DragMove();
    }

    private static bool IsInteractiveElement(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase
                or System.Windows.Controls.Primitives.TextBoxBase
                or System.Windows.Controls.ComboBox
                or System.Windows.Controls.Primitives.ScrollBar)
                return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    // ── Lock / click-through ─────────────────────────────────────────────
    private void LockBtn_Click(object sender, RoutedEventArgs e) => ToggleLock();

    private void ToggleLock()
    {
        _isLocked = !_isLocked;
        NativeMethods.SetClickThrough(this, _isLocked);
        LockBtn.Content = _isLocked ? "🔓" : "🔒";
        RootBorder.BorderBrush = _isLocked
            ? (System.Windows.Media.Brush)FindResource("AccentBrush")
            : (System.Windows.Media.Brush)FindResource("BorderBrush2");
    }

    // ── Toolbar actions ──────────────────────────────────────────────────
    private void ClearBtn_Click(object sender, RoutedEventArgs e)
    {
        Messages.Clear();
        ChatHistoryService.Clear();
    }

    private void MinimizeBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => System.Windows.Application.Current.Shutdown();

    private void AskInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SendBtn_Click(sender, e);
    }

    private async void SendBtn_Click(object sender, RoutedEventArgs e)
    {
        var question = AskInput.Text.Trim();
        if (string.IsNullOrEmpty(question)) return;

        AskInput.Text = string.Empty;
        AppendMessage(MessageRole.User, question);
        await AskFromTextAsync(question);
    }

    // ── Mic recording → Groq Whisper transcription → same Ask flow ──────
    private void MicBtn_Click(object sender, RoutedEventArgs e) => ToggleMicRecording();

    private void ToggleMicRecording()
    {
        if (_isRecording) StopRecordingAndTranscribe();
        else StartRecording();
    }

    private void StartRecording()
    {
        try
        {
            _recordStream = new MemoryStream();

            // Pin to the mic picked in Settings instead of whatever Windows currently thinks is
            // the "default" recording device — that default silently changes when you plug in
            // headphones, join a call, etc., which is what causes the wrong-audio-source bug.
            var deviceIndex = _settings.MicDeviceIndex;
            if (deviceIndex < 0 || deviceIndex >= WaveInEvent.DeviceCount) deviceIndex = 0;

            _waveIn = new WaveInEvent { DeviceNumber = deviceIndex, WaveFormat = new WaveFormat(16000, 1) };
            _waveWriter = new WaveFileWriter(_recordStream, _waveIn.WaveFormat);

            _waveIn.DataAvailable += (_, args) =>
            {
                _waveWriter?.Write(args.Buffer, 0, args.BytesRecorded);
            };

            _waveIn.StartRecording();
            _isRecording = true;

            MicBtn.Content = "⏹";
            StatusDot.Fill = (System.Windows.Media.Brush)FindResource("AccentRedBrush");
            StatusLabel.Text = "Recording";
        }
        catch (Exception ex)
        {
            AppendMessage(MessageRole.Assistant, $"Couldn't start the microphone: {ex.Message}");
        }
    }

    private async void StopRecordingAndTranscribe()
    {
        if (_waveIn == null) return;

        _waveIn.StopRecording();
        _waveWriter?.Flush();
        _isRecording = false;
        MicBtn.Content = "🎤";
        StatusDot.Fill = (System.Windows.Media.Brush)FindResource("AccentGreenBrush");
        StatusLabel.Text = "Listening";

        var wavBytes = _recordStream?.ToArray() ?? Array.Empty<byte>();

        _waveWriter?.Dispose();
        _waveIn.Dispose();
        _waveIn = null;
        _waveWriter = null;
        _recordStream = null;

        if (wavBytes.Length < 1000) return; // too short to bother transcribing

        var placeholder = AppendMessage(MessageRole.User, "Transcribing...");
        var result = await _transcriptionService.TranscribeAsync(wavBytes, _settings.GroqApiKey);

        if (!result.Ok)
        {
            placeholder.Text = $"Transcription error: {result.Error}";
            PersistHistory();
            return;
        }

        placeholder.Text = result.Text;
        PersistHistory();
        await AskFromTextAsync(result.Text);
    }

    /// <summary>Shared by the typed Ask box and the transcribed voice question.</summary>
    private async Task AskFromTextAsync(string question)
    {
        if (string.IsNullOrWhiteSpace(question)) return;

        var provider = ((System.Windows.Controls.ComboBoxItem)ProviderSelect.SelectedItem).Tag?.ToString() ?? "together";
        var apiKey = provider == "groq" ? _settings.GroqApiKey : _settings.TogetherApiKey;
        var model = string.IsNullOrWhiteSpace(_settings.Model) ? ModelInput.Text : _settings.Model;

        var placeholder = AppendMessage(MessageRole.Assistant, "Thinking...");
        var result = await _aiService.CallAsync(provider, apiKey, model, question);

        if (result.Ok)
            await StreamTextAsync(placeholder, CleanMarkdown(result.Text));
        else
            placeholder.Text = $"Error: {result.Error}";

        PersistHistory();
    }

    /// <summary>
    /// Safety net in case the model ignores the "plain text only" system instruction and still
    /// sends markdown syntax (**bold**, ### headers, `code`) — strips it so the overlay never
    /// shows raw asterisks/hashes, which read as unpolished/unprofessional on screen.
    /// </summary>
    private static string CleanMarkdown(string text)
    {
        text = Regex.Replace(text, @"\*\*(.+?)\*\*", "$1");   // **bold**
        text = Regex.Replace(text, @"(?<!\*)\*(?!\*)(.+?)\*", "$1"); // *italic*
        text = Regex.Replace(text, @"__(.+?)__", "$1");        // __bold__
        text = Regex.Replace(text, @"`([^`]+)`", "$1");        // `code`
        text = Regex.Replace(text, @"^#{1,6}\s*", "", RegexOptions.Multiline); // # headers
        text = Regex.Replace(text, @"^\s*[\*\+]\s+", "- ", RegexOptions.Multiline); // * / + bullets -> -
        return text.Trim();
    }

    private ChatMessageVm AppendMessage(MessageRole role, string text)
    {
        var msg = new ChatMessageVm { Role = role, Text = text };
        Messages.Add(msg);
        ContentScroll.ScrollToEnd();
        PersistHistory();
        return msg;
    }

    /// <summary>
    /// Snapshots the message list on the UI thread (cheap — just copying small strings), then
    /// hands the actual disk write to a background thread via Task.Run. Keeps every save
    /// off the render/input thread so it can never cause a stutter, no matter how big history gets.
    /// </summary>
    private void PersistHistory()
    {
        var snapshot = Messages
            .TakeLast(ChatHistoryService.MaxEntries)
            .Select(m => new ChatHistoryEntry { Role = m.Role.ToString(), Text = m.Text })
            .ToList();

        _ = Task.Run(() => ChatHistoryService.Save(snapshot));
    }

    /// <summary>
    /// Word-by-word streaming, frame-synced via CompositionTarget.Rendering instead of an
    /// async Task.Delay loop. The old version hopped threads every 18ms (Delay → dispatcher →
    /// layout → render) which is exactly the kind of timer jitter that reads as "stutter" on an
    /// always-on-top layered window. Rendering ties updates to WPF's actual render tick, so text
    /// growth, scrolling, and everything else on screen advance in the same frame — no jitter,
    /// and no more than one ScrollToEnd()/layout pass per real frame.
    /// </summary>
    private Task StreamTextAsync(ChatMessageVm target, string fullText)
    {
        target.Text = string.Empty;
        if (string.IsNullOrEmpty(fullText)) return Task.CompletedTask;

        var words = fullText.Split(' ');
        var tcs = new TaskCompletionSource();
        var sb = new StringBuilder();
        var stopwatch = Stopwatch.StartNew();
        const double msPerWord = 22;
        int shown = 0;

        void OnRendering(object? sender, EventArgs e)
        {
            int due = Math.Min(words.Length, (int)(stopwatch.Elapsed.TotalMilliseconds / msPerWord) + 1);
            if (due > shown)
            {
                for (; shown < due; shown++)
                    sb.Append(shown == 0 ? "" : " ").Append(words[shown]);
                target.Text = sb.ToString();

                // Scroll on every word instead of batching — one small continuous motion instead
                // of a visible jump every few words.
                ContentScroll.ScrollToEnd();
            }

            if (shown >= words.Length)
            {
                CompositionTarget.Rendering -= OnRendering;
                tcs.TrySetResult();
            }
        }

        CompositionTarget.Rendering += OnRendering;
        return tcs.Task;
    }

    // ── Settings modal ───────────────────────────────────────────────────
    private void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        TogetherKeyInput.Password = _settings.TogetherApiKey;
        GroqKeyInput.Password = _settings.GroqApiKey;
        ModelInput.Text = _settings.Model;
        ProviderSelect.SelectedIndex = _settings.Provider == "groq" ? 1 : 0;

        MicDeviceSelect.Items.Clear();
        for (int i = 0; i < WaveInEvent.DeviceCount; i++)
        {
            var caps = WaveInEvent.GetCapabilities(i);
            MicDeviceSelect.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = caps.ProductName, Tag = i });
        }
        var savedIndex = _settings.MicDeviceIndex;
        MicDeviceSelect.SelectedIndex = (savedIndex >= 0 && savedIndex < MicDeviceSelect.Items.Count) ? savedIndex : 0;

        SettingsOverlay.Visibility = Visibility.Visible;
    }

    private void SettingsCloseBtn_Click(object sender, RoutedEventArgs e)
        => SettingsOverlay.Visibility = Visibility.Collapsed;

    private void SettingsSaveBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.Provider = ((System.Windows.Controls.ComboBoxItem)ProviderSelect.SelectedItem).Tag?.ToString() ?? "together";
        _settings.Model = ModelInput.Text.Trim();
        _settings.TogetherApiKey = TogetherKeyInput.Password;
        _settings.GroqApiKey = GroqKeyInput.Password;
        if (MicDeviceSelect.SelectedItem is System.Windows.Controls.ComboBoxItem micItem && micItem.Tag is int micIndex)
            _settings.MicDeviceIndex = micIndex;
        SettingsService.Save(_settings);
        SettingsOverlay.Visibility = Visibility.Collapsed;
    }
}

/// <summary>
/// Attached property that turns plain "- " lines into proper bullet glyphs and renders
/// heading-looking lines (short, ends with ":") in a muted "dark white" so they read as
/// section titles instead of body text — all without any raw markdown syntax on screen.
/// </summary>
public static class TextFormatting
{
    private static readonly SolidColorBrush HeadingBrush = new(System.Windows.Media.Color.FromRgb(0xB9, 0xBD, 0xCB));
    private static readonly SolidColorBrush BodyBrush = new(System.Windows.Media.Color.FromRgb(0xED, 0xEF, 0xF5));

    static TextFormatting()
    {
        HeadingBrush.Freeze();
        BodyBrush.Freeze();
    }

    public static readonly DependencyProperty FormattedTextProperty =
        DependencyProperty.RegisterAttached("FormattedText", typeof(string), typeof(TextFormatting),
            new PropertyMetadata(null, OnFormattedTextChanged));

    public static void SetFormattedText(DependencyObject obj, string value) => obj.SetValue(FormattedTextProperty, value);
    public static string GetFormattedText(DependencyObject obj) => (string)obj.GetValue(FormattedTextProperty);

    private static void OnFormattedTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not System.Windows.Controls.TextBlock tb) return;
        tb.Inlines.Clear();

        var text = e.NewValue as string ?? string.Empty;
        var lines = text.Replace("\r\n", "\n").Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            bool isBullet = trimmed.StartsWith("- ") || trimmed.StartsWith("• ");
            bool isHeading = !isBullet && line.TrimEnd().EndsWith(":") && line.Trim().Length is > 0 and < 70;

            if (isBullet)
            {
                tb.Inlines.Add(new Run("•  " + trimmed[2..]) { Foreground = BodyBrush });
            }
            else if (isHeading)
            {
                tb.Inlines.Add(new Run(line.Trim()) { Foreground = HeadingBrush, FontWeight = FontWeights.SemiBold });
            }
            else
            {
                tb.Inlines.Add(new Run(line) { Foreground = BodyBrush });
            }

            if (i < lines.Length - 1) tb.Inlines.Add(new LineBreak());
        }
    }
}

/// <summary>Lightweight view-model wrapper so the ItemsControl can bind Role/Text/RoleLabel.</summary>
public class ChatMessageVm : ChatMessage
{
    public string RoleLabel => Role == MessageRole.User ? "YOU" : "ASSISTANT";

    public Visibility IsUserVisibility => Role == MessageRole.User ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IsAssistantVisibility => Role == MessageRole.User ? Visibility.Collapsed : Visibility.Visible;
    public double QuestionFontSize => 14;
    public FontWeight QuestionFontWeight => FontWeights.SemiBold;
}
