using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PixelBar.App.Controls;
using PixelBar.App.Services;
using PixelBar.Assistant;
using PixelBar.Assistant.Voice;
using PixelBar.Driver;
using PixelBar.Driver.Audio;
using PixelBar.Driver.Protocol;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;

namespace PixelBar.App;

public partial class MainWindow : Window
{
    private readonly SpeakerController _controller;
    private readonly AiTuningAssistant _assistant;
    private readonly SmartSpeakerCoordinator _smartSpeaker;
    private readonly AudioVisualizerService _audioVisualizer;
    private readonly PixelScreenDashboardService _screenDashboard;
    private readonly AutoGenreEqService _autoGenreEq;

    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _jsonSaveTimer;
    private readonly DispatcherTimer _volumeDebounceTimer;
    private readonly DispatcherTimer _lightDebounceTimer;
    private readonly DispatcherTimer _galleryClockTimer;
    private readonly NotifyIcon _trayIcon;

    private readonly List<(Slider Slider, TextBlock ValueText)> _swSliders = new();
    private readonly List<Button> _presetButtons = new();

    // Lighting Control state (no raw hex input!)
    private PixelBarLightEffect _selectedLightEffect = PixelBarLightEffect.Breathing;
    private Color _selectedLightColor = Color.FromRgb(0x0A, 0x84, 0xFF);
    private readonly Dictionary<PixelBarLightEffect, Button> _lightModeButtons = new();
    private readonly List<(Button Btn, Color Color)> _lightSwatchButtons = new();

    // Lyrics & Personalized Gallery state
    private PixelBarTextColor _selectedLyricsColor = PixelBarTextColor.Cyan;
    private readonly Dictionary<PixelBarTextColor, Button> _lyricsColorButtons = new();
    private PixelPresetCategory _selectedCategory = PixelPresetCategory.Clock;
    private PixelBarTextColor _selectedGalleryColor = PixelBarTextColor.Blue;
    private string _selectedPresetId = "clk-native";
    private readonly Dictionary<PixelPresetCategory, Button> _categoryButtons = new();
    private readonly Dictionary<PixelBarTextColor, Button> _screenColorButtons = new();
    private readonly List<PixelBannerPreviewControl> _galleryCards = new();

    private readonly object _apoPumpLock = new();
    private EqProfile? _pendingApoProfile;
    private bool _apoPumpRunning;

    // A/B blind comparison slots + Macro 4-axis base curve
    private EqProfile _slotA;
    private EqProfile _slotB;
    private bool _activeIsSlotB;
    private float[] _macroBaseGains = new float[10];

    private int? _pendingVolume;
    private bool _apoAttached;
    private bool _suppressUiEvents = true;
    private bool _allowTrayExit;
    private bool _isLightTheme;
    private long _ledAnimSeq;
    private long _lastOrbLevelTick;
    private Storyboard? _orbPulseStoryboard;
    private bool _orbPulsing;

    public MainWindow()
    {
        InitializeComponent();

        _controller = new SpeakerController(autoConnect: false);
        _assistant = new AiTuningAssistant(_controller);
        _smartSpeaker = new SmartSpeakerCoordinator(_controller, _assistant);
        _audioVisualizer = new AudioVisualizerService(_controller);
        _screenDashboard = new PixelScreenDashboardService(_controller);
        _autoGenreEq = new AutoGenreEqService();

        _slotA = _controller.CurrentEq.Clone();
        _slotB = EqPresets.FindByName("clear-desk") ?? new EqProfile();
        SnapshotMacroBase(_controller.CurrentEq);

        _controller.StateChanged += fromSlider =>
        {
            if (!fromSlider) Dispatcher.BeginInvoke(SyncUiFromController);
        };
        _assistant.ToolExecuted += ev => Dispatcher.BeginInvoke(() => AppendToolBadge(ev));
        _smartSpeaker.StatusChanged += st => Dispatcher.BeginInvoke(() => UpdateVoiceUi(st));
        _smartSpeaker.UserVoiceTranscribed += text => Dispatcher.BeginInvoke(() => AppendUserMessage($"🎤 {text}"));
        _smartSpeaker.AssistantVoiceReplied += turn => Dispatcher.BeginInvoke(() => AppendAssistantMessage(turn.ReplyText));
        _smartSpeaker.TimerAlertTriggered += msg => Dispatcher.BeginInvoke(() => AppendAssistantMessage($"⏰ {msg}"));
        _smartSpeaker.VoiceProfileChanged += profile => Dispatcher.BeginInvoke(() => SelectVoiceProfileInUi(profile.Id));
        _smartSpeaker.VoiceWarning += msg => Dispatcher.BeginInvoke(() => AppendAssistantMessage($"⚠️ {msg}"));
        _smartSpeaker.VoiceEngine.MicLevelChanged += OnMicLevelChanged;

        _audioVisualizer.SpectrumUpdated += bands => Dispatcher.BeginInvoke(() => EqCurve.SetSpectrum(bands));

        _screenDashboard.ActiveModeChanged += mode => Dispatcher.BeginInvoke(() => SyncScreenModeToggles(mode));
        _screenDashboard.PreviewUpdated += st => Dispatcher.BeginInvoke(() => UpdateLedPreviewUi(st));
        _screenDashboard.LyricsSnapshotUpdated += snap => Dispatcher.BeginInvoke(() => UpdateLyricsSnapshotUi(snap));

        _autoGenreEq.StatusUpdated += st => Dispatcher.BeginInvoke(() => UpdateAutoGenreUi(st));
        _autoGenreEq.AutoEqMatched += (cls, title, artist) => Dispatcher.BeginInvoke(() => ApplyAutoMatchedGenreEq(cls, title, artist));
        _screenDashboard.GalleryStatusUpdated += msg => Dispatcher.BeginInvoke(() => GalleryActiveLabel.Text = msg);

        // Keep active Lyrics / Dynamic Clock Banners alive after AI voice replies instead of overwriting with Clock!
        _smartSpeaker.IsExternalScreenModeActive = () => _screenDashboard.ActiveMode != PixelScreenMode.Manual;
        _smartSpeaker.ResumeExternalScreenRequested = () => _screenDashboard.ForceRefreshCurrentMode();

        BuildPresetButtons();
        BuildSoftwareEqSliders();
        BuildLightingControls();
        BuildLyricsColorDots();
        BuildPixelScreenGallery();
        InitSettingsInputs();
        ApplyTheme(string.Equals(_assistant.Config.Theme, "light", StringComparison.OrdinalIgnoreCase), animate: false);

        _trayIcon = CreateTrayIcon();

        _jsonSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _jsonSaveTimer.Tick += (_, _) =>
        {
            _jsonSaveTimer.Stop();
            var snap = _controller.CurrentEq.Clone();
            _ = Task.Run(() => _controller.ApoClient.SaveProfileJson(snap));
        };

        _volumeDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _volumeDebounceTimer.Tick += (_, _) =>
        {
            _volumeDebounceTimer.Stop();
            if (_pendingVolume.HasValue)
            {
                int v = _pendingVolume.Value;
                _pendingVolume = null;
                _ = Task.Run(() => _controller.SetVolume(v, notify: false));
            }
        };

        _lightDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(110) };
        _lightDebounceTimer.Tick += (_, _) =>
        {
            _lightDebounceTimer.Stop();
            PushSelectedLightToSpeaker();
        };

        _galleryClockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _galleryClockTimer.Tick += (_, _) =>
        {
            if (ViewLight.Visibility == Visibility.Visible && PixelGalleryGrid.Visibility == Visibility.Visible)
            {
                foreach (var card in _galleryCards) card.RefreshClock();
            }
        };
        _galleryClockTimer.Start();

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _statusTimer.Tick += (_, _) => RefreshStatusIndicators();
        _statusTimer.Start();

        SyncUiFromController();
        RefreshStatusIndicators();

        // Connect to USB HID hardware asynchronously in background
        _ = Task.Run(() =>
        {
            _controller.TryConnect();
            Dispatcher.BeginInvoke(SyncHardwareVolumeOnly);
        });

        AppendAssistantMessage("你好！可以点右侧 🎤 直接说话或开启「唤醒『小再』」，支持调 EQ、换男女声线、切歌、倒计时、控灯和点阵屏歌词。");

        if (_assistant.Config.AutoGenreEqEnabled)
        {
            SetCheckSilently(AutoGenreEqCheck, true);
            AutoGenreRefreshBtn.Visibility = Visibility.Visible;
            _autoGenreEq.SetEnabled(true);
        }

        if (_assistant.Config.VoiceWakeEnabled && _smartSpeaker.ModelsAvailable)
        {
            _ = Task.Run(() =>
            {
                try { _smartSpeaker.SetWakeEnabled(true); }
                catch (Exception ex) { Dispatcher.BeginInvoke(() => AppendAssistantMessage($"语音唤醒初始化失败：{ex.Message}")); }
            });
        }
    }

    // ==================== Apple Frameless Chrome, Theme & Smooth Motion ====================

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        SyncLightingPreviewUi();
        RootShell.Opacity = 0;
        WindowScale.ScaleX = 0.985;
        WindowScale.ScaleY = 0.985;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        RootShell.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.985, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.985, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
    }

    private void WinMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void WinMax_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        WinMaxBtn.Content = WindowState == WindowState.Maximized ? "❐" : "▢";
        RootShell.Margin = WindowState == WindowState.Maximized ? new Thickness(6) : new Thickness(0);
    }

    private void WinClose_Click(object sender, RoutedEventArgs e) => Close();

    private void ThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        ApplyTheme(!_isLightTheme, animate: true);
        _assistant.Config.Theme = _isLightTheme ? "light" : "dark";
        try { _assistant.Config.SaveSettings(); } catch { }
    }

    private void ApplyTheme(bool isLight, bool animate)
    {
        _isLightTheme = isLight;
        var res = System.Windows.Application.Current.Resources;

        static SolidColorBrush Solid(byte r, byte g, byte b, byte a = 255)
        {
            var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            br.Freeze();
            return br;
        }

        if (isLight)
        {
            res["CanvasBg"] = Solid(0xF5, 0xF5, 0xF7);
            res["WindowBorderBrush"] = Solid(0x00, 0x00, 0x00, 0x1A);
            res["CardBg"] = Solid(0xFF, 0xFF, 0xFF);
            res["InnerBg"] = Solid(0xF2, 0xF2, 0xF7);
            res["PillBg"] = Solid(0xEA, 0xEA, 0xEE);
            res["PillHoverBg"] = Solid(0xDF, 0xDF, 0xE6);
            res["PillBorderBrush"] = Solid(0x00, 0x00, 0x00, 0x14);
            res["PillHoverBorderBrush"] = Solid(0x00, 0x00, 0x00, 0x26);
            res["SegmentedBg"] = Solid(0xE8, 0xE8, 0xED);
            res["SegmentedThumbBg"] = Solid(0xFF, 0xFF, 0xFF);
            res["SegmentedThumbBorder"] = Solid(0x00, 0x00, 0x00, 0x10);
            res["TextPrimary"] = Solid(0x1D, 0x1D, 0x1F);
            res["TextSecondary"] = Solid(0x6E, 0x6E, 0x73);
            res["TextOnGhost"] = Solid(0x1D, 0x1D, 0x1F);
            res["PresetBg"] = Solid(0xF0, 0xF0, 0xF5);
            res["PresetFg"] = Solid(0x48, 0x48, 0x4D);
            res["PresetActiveBg"] = Solid(0x1D, 0x1D, 0x1F);
            res["PresetActiveFg"] = Solid(0xFF, 0xFF, 0xFF);
            res["InputBg"] = Solid(0xFF, 0xFF, 0xFF);
            res["InputFocusBg"] = Solid(0xFF, 0xFF, 0xFF);
            res["InputBorder"] = Solid(0x00, 0x00, 0x00, 0x22);
            res["ComboBg"] = Solid(0xFF, 0xFF, 0xFF);
            res["ComboHoverBg"] = Solid(0xF7, 0xF7, 0xFA);
            res["ComboPopupBg"] = Solid(0xFF, 0xFF, 0xFF);
            res["ComboItemHoverBg"] = Solid(0x00, 0x00, 0x00, 0x10);
            res["SliderTrackBg"] = Solid(0xD8, 0xD8, 0xDE);
            res["ToggleOffBg"] = Solid(0xD1, 0xD1, 0xD6);
            res["ScrollThumbBg"] = Solid(0x00, 0x00, 0x00, 0x26);
            res["ScrollThumbHoverBg"] = Solid(0x00, 0x00, 0x00, 0x44);
            res["ChromeHoverBg"] = Solid(0x00, 0x00, 0x00, 0x12);
            res["AssistantBubbleBg"] = Solid(0xEF, 0xEF, 0xF4);
            res["AssistantBubbleBorder"] = Solid(0x00, 0x00, 0x00, 0x10);
            res["BadgeBg"] = Solid(0xE8, 0xF2, 0xFF);
            res["AccentBlue"] = Solid(0x00, 0x71, 0xE3);
            res["AccentBlueHover"] = Solid(0x00, 0x77, 0xED);
            res["AccentText"] = Solid(0x00, 0x71, 0xE3);
            res["CardBorderBrush"] = Solid(0x00, 0x00, 0x00, 0x14);
            res["InnerBorderBrush"] = Solid(0x00, 0x00, 0x00, 0x12);
            LeftCardShadow.Opacity = 0.06;
            RightCardShadow.Opacity = 0.06;
            NavThumbShadow.Opacity = 0.10;
            ThemeToggleBtn.Content = "☾ 纯黑";
        }
        else
        {
            res["CanvasBg"] = Solid(0x00, 0x00, 0x00);
            res["WindowBorderBrush"] = Solid(0xFF, 0xFF, 0xFF, 0x22);
            res["CardBg"] = Solid(0x11, 0x11, 0x13);
            res["InnerBg"] = Solid(0x07, 0x07, 0x08);
            res["PillBg"] = Solid(0x1B, 0x1B, 0x1E);
            res["PillHoverBg"] = Solid(0x27, 0x27, 0x2B);
            res["PillBorderBrush"] = Solid(0xFF, 0xFF, 0xFF, 0x1E);
            res["PillHoverBorderBrush"] = Solid(0xFF, 0xFF, 0xFF, 0x36);
            res["SegmentedBg"] = Solid(0x11, 0x11, 0x13);
            res["SegmentedThumbBg"] = Solid(0x27, 0x27, 0x2B);
            res["SegmentedThumbBorder"] = Solid(0xFF, 0xFF, 0xFF, 0x22);
            res["TextPrimary"] = Solid(0xF5, 0xF5, 0xF7);
            res["TextSecondary"] = Solid(0x8E, 0x8E, 0x93);
            res["TextOnGhost"] = Solid(0xE5, 0xE5, 0xEA);
            res["PresetBg"] = Solid(0x18, 0x18, 0x1B);
            res["PresetFg"] = Solid(0xB0, 0xB0, 0xB5);
            res["PresetActiveBg"] = Solid(0xF5, 0xF5, 0xF7);
            res["PresetActiveFg"] = Solid(0x00, 0x00, 0x00);
            res["InputBg"] = Solid(0x0A, 0x0A, 0x0C);
            res["InputFocusBg"] = Solid(0x12, 0x12, 0x15);
            res["InputBorder"] = Solid(0xFF, 0xFF, 0xFF, 0x20);
            res["ComboBg"] = Solid(0x1A, 0x1A, 0x1D);
            res["ComboHoverBg"] = Solid(0x25, 0x25, 0x29);
            res["ComboPopupBg"] = Solid(0x15, 0x15, 0x18);
            res["ComboItemHoverBg"] = Solid(0xFF, 0xFF, 0xFF, 0x20);
            res["SliderTrackBg"] = Solid(0x26, 0x26, 0x2A);
            res["ToggleOffBg"] = Solid(0x2C, 0x2C, 0x30);
            res["ScrollThumbBg"] = Solid(0xFF, 0xFF, 0xFF, 0x2C);
            res["ScrollThumbHoverBg"] = Solid(0xFF, 0xFF, 0xFF, 0x4C);
            res["ChromeHoverBg"] = Solid(0xFF, 0xFF, 0xFF, 0x20);
            res["AssistantBubbleBg"] = Solid(0x1A, 0x1A, 0x1D);
            res["AssistantBubbleBorder"] = Solid(0xFF, 0xFF, 0xFF, 0x18);
            res["BadgeBg"] = Solid(0x1B, 0x1B, 0x1F);
            res["AccentBlue"] = Solid(0x0A, 0x84, 0xFF);
            res["AccentBlueHover"] = Solid(0x2E, 0x96, 0xFF);
            res["AccentText"] = Solid(0x64, 0xD2, 0xFF);

            var cardRim = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF), 0),
                    new(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF), 0.35),
                    new(Color.FromArgb(0x0B, 0xFF, 0xFF, 0xFF), 1)
                }, new System.Windows.Point(0, 0), new System.Windows.Point(0, 1));
            cardRim.Freeze();
            res["CardBorderBrush"] = cardRim;

            var innerRim = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF), 0),
                    new(Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF), 1)
                }, new System.Windows.Point(0, 0), new System.Windows.Point(0, 1));
            innerRim.Freeze();
            res["InnerBorderBrush"] = innerRim;

            LeftCardShadow.Opacity = 0.42;
            RightCardShadow.Opacity = 0.42;
            NavThumbShadow.Opacity = 0.30;
            ThemeToggleBtn.Content = "☀ 浅色";
        }

        EqCurve.IsLightTheme = isLight;
        RefreshDynamicLabelColors();
        UpdateLightModeHighlight();
        UpdateCategoryButtonHighlight();

        if (animate)
        {
            RootShell.Opacity = 0.90;
            RootShell.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.90, 1.0, TimeSpan.FromMilliseconds(190))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
        }
    }

    private void RefreshDynamicLabelColors()
    {
        var activeBrush = new SolidColorBrush(_isLightTheme ? Color.FromRgb(0x00, 0x71, 0xE3) : Color.FromRgb(0x64, 0xD2, 0xFF));
        var mutedBrush = new SolidColorBrush(_isLightTheme ? Color.FromRgb(0x6E, 0x6E, 0x73) : Color.FromRgb(0x8E, 0x8E, 0x93));
        for (int i = 0; i < _swSliders.Count && i < _controller.CurrentEq.Bands.Count; i++)
        {
            float g = _controller.CurrentEq.Bands[i].GainDb;
            _swSliders[i].ValueText.Foreground = Math.Abs(g) > 0.05f ? activeBrush : mutedBrush;
        }
    }

    private void Nav_Changed(object sender, RoutedEventArgs e)
    {
        if (ViewEq is null || ViewLight is null || NavThumbTransform is null) return;

        int index = NavEq.IsChecked == true ? 0 : 1;
        double targetX = index * 118.0;

        NavThumbTransform.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(targetX, TimeSpan.FromMilliseconds(250))
            {
                EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
            });

        ViewEq.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        ViewLight.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        AnimateReveal(index == 0 ? (UIElement)ViewEq : ViewLight, index == 0 ? ViewEqShift : ViewLightShift, fromY: 14, durationMs: 240);

        // Auto-pause WASAPI spectrum capture when EQ tab is hidden so idle CPU stays ~0%
        UpdateVisualizerActiveState();
    }

    private void UpdateVisualizerActiveState()
    {
        if (_audioVisualizer is null || VisualizerCheck is null || ViewEq is null) return;
        bool shouldRun = VisualizerCheck.IsChecked == true && IsVisible && WindowState != WindowState.Minimized && ViewEq.Visibility == Visibility.Visible;
        _audioVisualizer.SetVisualizerEnabled(shouldRun);
    }

    private static void AnimateReveal(UIElement element, TranslateTransform? shift = null, double fromY = 12, int durationMs = 220)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(durationMs);
        element.Opacity = 0;
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        if (shift is not null)
        {
            shift.Y = fromY;
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, dur) { EasingFunction = ease });
        }
    }

    // ==================== UI Builders ====================

    private void BuildPresetButtons()
    {
        PresetWrapPanel.Children.Clear();
        _presetButtons.Clear();

        foreach (var preset in EqPresets.BuiltIns)
        {
            string label = preset.Description.Split('—')[0].Trim();
            string key = preset.Name;
            var btn = new Button
            {
                Content = label,
                ToolTip = preset.Description,
                Tag = key,
                Style = (Style)FindResource("PresetChip")
            };
            btn.Click += (_, _) => ApplyPresetInstant(key);
            PresetWrapPanel.Children.Add(btn);
            _presetButtons.Add(btn);
        }

        // User-saved custom presets (right-click to delete)
        foreach (var custom in _controller.ApoClient.LoadCustomPresets())
        {
            string key = custom.Name;
            var btn = new Button
            {
                Content = $"★ {custom.Name}",
                ToolTip = $"{custom.Description}（右键可删除）",
                Tag = key,
                Style = (Style)FindResource("PresetChip")
            };
            btn.Click += (_, _) => ApplyCustomPreset(key);
            var ctx = new System.Windows.Controls.ContextMenu();
            var del = new System.Windows.Controls.MenuItem { Header = $"删除自定义预设「{key}」" };
            del.Click += (_, _) =>
            {
                _controller.ApoClient.DeleteCustomPreset(key);
                BuildPresetButtons();
                UpdatePresetChipHighlight(_controller.CurrentEq.Name);
            };
            ctx.Items.Add(del);
            btn.ContextMenu = ctx;
            PresetWrapPanel.Children.Add(btn);
            _presetButtons.Add(btn);
        }

        // "+ 保存预设" chip
        var saveBtn = new Button
        {
            Content = "+ 保存预设",
            ToolTip = "将当前 10 段 EQ 曲线保存为自定义预设",
            Style = (Style)FindResource("PresetChip")
        };
        saveBtn.Click += (_, _) =>
        {
            SavePresetDrawer.Visibility = SavePresetDrawer.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (SavePresetDrawer.Visibility == Visibility.Visible)
            {
                CustomPresetNameBox.Text = $"我的预设 {_controller.ApoClient.LoadCustomPresets().Count + 1}";
                CustomPresetNameBox.Focus();
                CustomPresetNameBox.SelectAll();
            }
        };
        PresetWrapPanel.Children.Add(saveBtn);
    }

    private void BuildSoftwareEqSliders()
    {
        SoftwareEqGrid.Children.Clear();
        _swSliders.Clear();

        for (int i = 0; i < EqProfile.Standard10BandFrequencies.Length; i++)
        {
            float hz = EqProfile.Standard10BandFrequencies[i];
            int idx = i;

            var grid = new Grid { Margin = new Thickness(1, 0, 1, 0) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var valText = new TextBlock
            {
                Text = "0.0",
                HorizontalAlignment = HorizontalAlignment.Center,
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Margin = new Thickness(0, 0, 0, 5)
            };
            valText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            Grid.SetRow(valText, 0);

            var slider = new Slider
            {
                Orientation = Orientation.Vertical,
                Minimum = -12,
                Maximum = 12,
                Value = 0,
                TickFrequency = 0.5,
                IsSnapToTickEnabled = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 2)
            };
            slider.ValueChanged += (_, _) =>
            {
                if (_suppressUiEvents) return;
                float g = (float)slider.Value;
                valText.Text = FormatDb(g);
                valText.Foreground = Math.Abs(g) > 0.05f
                    ? new SolidColorBrush(_isLightTheme ? Color.FromRgb(0x00, 0x71, 0xE3) : Color.FromRgb(0x64, 0xD2, 0xFF))
                    : new SolidColorBrush(_isLightTheme ? Color.FromRgb(0x6E, 0x6E, 0x73) : Color.FromRgb(0x8E, 0x8E, 0x93));

                _controller.CurrentEq.Bands[idx].GainDb = g;
                _controller.CurrentEq.Name = "Custom";
                SnapshotMacroBase(_controller.CurrentEq);
                ResetMacroSlidersOnly();
                SaveActiveAbSlot();
                UpdatePresetChipHighlight("Custom");

                EqCurve.SetProfile(_controller.CurrentEq, animate: false);
                EnqueueFastApoPush(_controller.CurrentEq);
            };
            Grid.SetRow(slider, 1);

            var freqText = new TextBlock
            {
                Text = hz >= 1000 ? $"{hz / 1000f:0.#}k" : $"{hz:0}",
                HorizontalAlignment = HorizontalAlignment.Center,
                FontSize = 11.5,
                Margin = new Thickness(0, 5, 0, 0)
            };
            freqText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            Grid.SetRow(freqText, 2);

            grid.Children.Add(valText);
            grid.Children.Add(slider);
            grid.Children.Add(freqText);
            SoftwareEqGrid.Children.Add(grid);
            _swSliders.Add((slider, valText));
        }
    }

    private void BuildLightingControls()
    {
        LightModePanel.Children.Clear();
        _lightModeButtons.Clear();

        var modes = new (PixelBarLightEffect Effect, string Label, string Tip)[]
        {
            (PixelBarLightEffect.Breathing, "呼吸", "柔和呼吸渐变"),
            (PixelBarLightEffect.Static,    "常亮", "纯色静态氛围灯"),
            (PixelBarLightEffect.Flow,      "流动", "流光环绕效果"),
            (PixelBarLightEffect.ColorTide, "潮汐", "幻彩潮汐涌动"),
            (PixelBarLightEffect.Ripple,    "涟漪", "水波涟漪光效"),
            (PixelBarLightEffect.Dynamic,   "动态", "多彩动态光影"),
        };

        foreach (var (eff, label, tip) in modes)
        {
            var effect = eff;
            var btn = new Button
            {
                Content = label,
                ToolTip = tip,
                Style = (Style)FindResource("PresetChip"),
                Padding = new Thickness(12, 4, 12, 4),
                Margin = new Thickness(0, 0, 6, 4),
                FontSize = 12
            };
            btn.Click += (_, _) =>
            {
                _selectedLightEffect = effect;
                UpdateLightModeHighlight();
                SyncLightingPreviewUi();
                PushSelectedLightToSpeaker();
            };
            LightModePanel.Children.Add(btn);
            _lightModeButtons[effect] = btn;
        }

        LightSwatchPanel.Children.Clear();
        _lightSwatchButtons.Clear();

        var swatches = new (string Name, Color Color)[]
        {
            ("落日橙", Color.FromRgb(0xFF, 0x8C, 0x42)),
            ("星海蓝", Color.FromRgb(0x0A, 0x84, 0xFF)),
            ("冰川青", Color.FromRgb(0x32, 0xD2, 0xFF)),
            ("极光绿", Color.FromRgb(0x30, 0xD1, 0x58)),
            ("樱花粉", Color.FromRgb(0xFF, 0x5E, 0x8A)),
            ("幻夜紫", Color.FromRgb(0xBF, 0x5A, 0xF2)),
            ("暖阳金", Color.FromRgb(0xFF, 0xD6, 0x0A)),
            ("纯净白", Color.FromRgb(0xF5, 0xF5, 0xF7)),
        };

        foreach (var (name, color) in swatches)
        {
            var col = color;
            var btn = new Button
            {
                Style = (Style)FindResource("ColorSwatchBtn"),
                Background = new SolidColorBrush(col),
                ToolTip = name,
                Width = 20,
                Height = 20,
                Margin = new Thickness(0, 0, 5, 0)
            };
            btn.Click += (_, _) =>
            {
                if (_selectedLightEffect == PixelBarLightEffect.Off)
                    _selectedLightEffect = PixelBarLightEffect.Static;
                _selectedLightColor = col;
                LightColorWheel.SetColor(col, raiseEvent: false);
                UpdateLightModeHighlight();
                SyncLightingPreviewUi();
                PushSelectedLightToSpeaker();
            };
            LightSwatchPanel.Children.Add(btn);
            _lightSwatchButtons.Add((btn, col));
        }

        LightColorWheel.SetColor(_selectedLightColor, raiseEvent: false);
        LightColorWheel.ColorChanged += col =>
        {
            if (_selectedLightEffect == PixelBarLightEffect.Off)
                _selectedLightEffect = PixelBarLightEffect.Static;
            _selectedLightColor = col;
            UpdateLightModeHighlight();
            SyncLightingPreviewUi();
            _lightDebounceTimer.Stop();
            _lightDebounceTimer.Start();
        };
        LightColorWheel.ColorCommitted += col =>
        {
            _selectedLightColor = col;
            _lightDebounceTimer.Stop();
            SyncLightingPreviewUi();
            PushSelectedLightToSpeaker();
        };

        UpdateLightModeHighlight();
        SyncLightingPreviewUi();
    }

    private void BuildLyricsColorDots()
    {
        LyricsColorDotsPanel.Children.Clear();
        _lyricsColorButtons.Clear();

        var ledColors = GetLedColorOptions();
        foreach (var (enumCol, name, uiColor) in ledColors)
        {
            var chosen = enumCol;
            var btn = new Button
            {
                Style = (Style)FindResource("ColorSwatchBtn"),
                Background = new SolidColorBrush(uiColor),
                ToolTip = $"歌词字色：{name}",
                Width = 15,
                Height = 15,
                Margin = new Thickness(0, 0, 4, 0)
            };
            btn.Click += (_, _) =>
            {
                _selectedLyricsColor = chosen;
                UpdateLyricsColorDotHighlight();
                ApplyLyricsStyleFromUi(save: true);
            };
            LyricsColorDotsPanel.Children.Add(btn);
            _lyricsColorButtons[chosen] = btn;
        }
        UpdateLyricsColorDotHighlight();
    }

    private void BuildPixelScreenGallery()
    {
        // Build TempoHub-style Screen LED Theme Color Dots
        ScreenColorDotsPanel.Children.Clear();
        _screenColorButtons.Clear();

        foreach (var (enumCol, name, uiColor) in GetLedColorOptions())
        {
            var chosen = enumCol;
            var btn = new Button
            {
                Style = (Style)FindResource("ColorSwatchBtn"),
                Background = new SolidColorBrush(uiColor),
                ToolTip = $"像素屏灯色：{name}",
                Width = 19,
                Height = 19,
                Margin = new Thickness(0, 0, 6, 0)
            };
            btn.Click += (_, _) =>
            {
                _selectedGalleryColor = chosen;
                UpdateScreenColorDotHighlight();
                ApplyGalleryThemeColorVisuals();
                _screenDashboard.SetGalleryColor(chosen);
            };
            ScreenColorDotsPanel.Children.Add(btn);
            _screenColorButtons[chosen] = btn;
        }
        UpdateScreenColorDotHighlight();

        // Build TempoHub-style Category Pill Bar
        PixelCategoryPanel.Children.Clear();
        _categoryButtons.Clear();

        foreach (var (cat, label, icon) in PixelScreenCatalog.Categories)
        {
            var category = cat;
            var btn = new Button
            {
                Content = $"{icon} {label}",
                Style = (Style)FindResource("PresetChip"),
                Padding = new Thickness(10, 4.5, 10, 4.5),
                Margin = new Thickness(0, 0, 5, 4),
                FontSize = 12
            };
            btn.Click += (_, _) => SelectPixelCategory(category, animate: true);
            PixelCategoryPanel.Children.Add(btn);
            _categoryButtons[category] = btn;
        }

        SelectPixelCategory(PixelPresetCategory.Clock, animate: false);
    }

    private static (PixelBarTextColor ColorEnum, string Name, Color UiColor)[] GetLedColorOptions() =>
    [
        (PixelBarTextColor.Blue,    "冰海蓝", Color.FromRgb(0x4D, 0xA3, 0xFF)),
        (PixelBarTextColor.Cyan,    "极光青", Color.FromRgb(0x5A, 0xE6, 0xFF)),
        (PixelBarTextColor.White,   "纯净白", Color.FromRgb(0xF2, 0xF4, 0xF8)),
        (PixelBarTextColor.Green,   "翡翠绿", Color.FromRgb(0x34, 0xE0, 0x7A)),
        (PixelBarTextColor.Yellow,  "暖阳黄", Color.FromRgb(0xFF, 0xD8, 0x4D)),
        (PixelBarTextColor.Red,     "炽焰红", Color.FromRgb(0xFF, 0x5A, 0x5F)),
        (PixelBarTextColor.Magenta, "霓虹粉", Color.FromRgb(0xF5, 0x6A, 0xFF)),
    ];

    private static Color ToUiLedColor(PixelBarTextColor color) => color switch
    {
        PixelBarTextColor.Blue    => Color.FromRgb(0x52, 0xAD, 0xFF),
        PixelBarTextColor.Cyan    => Color.FromRgb(0x5A, 0xE6, 0xFF),
        PixelBarTextColor.White   => Color.FromRgb(0xF2, 0xF4, 0xF8),
        PixelBarTextColor.Green   => Color.FromRgb(0x34, 0xE0, 0x7A),
        PixelBarTextColor.Yellow  => Color.FromRgb(0xFF, 0xD8, 0x4D),
        PixelBarTextColor.Red     => Color.FromRgb(0xFF, 0x5A, 0x5F),
        PixelBarTextColor.Magenta => Color.FromRgb(0xF5, 0x6A, 0xFF),
        _ => Color.FromRgb(0x52, 0xAD, 0xFF)
    };

    private void InitSettingsInputs()
    {
        var cfg = _assistant.Config;
        ApiUrlBox.Text = cfg.LlmBaseUrl;
        ApiModelBox.Text = cfg.LlmModel;
        VoiceWakeCheck.IsChecked = cfg.VoiceWakeEnabled && _smartSpeaker.ModelsAvailable;
        SpeakReplyCheck.IsChecked = cfg.SpeakVoiceReplies;

        VoiceProfileCombo.Items.Clear();
        foreach (var v in OfflineNeuralTts.AvailableVoices)
        {
            if (v.Engine == TtsEngineKind.Kokoro && !_smartSpeaker.Tts.KokoroAvailable) continue;
            if (v.Engine == TtsEngineKind.Melo && !_smartSpeaker.Tts.MeloAvailable) continue;
            VoiceProfileCombo.Items.Add(new ComboBoxItem { Content = v.DisplayName, Tag = v.Id });
        }
        SelectVoiceProfileInUi(_smartSpeaker.Tts.ResolveProfile(cfg.TtsVoice).Id);

        int bestSpeedIdx = 1;
        double bestDiff = double.MaxValue;
        for (int i = 0; i < TtsSpeedCombo.Items.Count; i++)
        {
            if (TtsSpeedCombo.Items[i] is ComboBoxItem item &&
                double.TryParse(item.Tag as string, NumberStyles.Float, CultureInfo.InvariantCulture, out double s))
            {
                double d = Math.Abs(s - cfg.TtsSpeed);
                if (d < bestDiff) { bestDiff = d; bestSpeedIdx = i; }
            }
        }
        TtsSpeedCombo.SelectedIndex = bestSpeedIdx;
        InitLyricsControlsFromConfig(cfg);
        AiModelBadge.Text = $"语音已关 · {(cfg.IsConfigured ? cfg.LlmModel : "离线规则")}";
    }

    private void InitLyricsControlsFromConfig(AssistantConfig cfg)
    {
        SelectComboByTag(LyricsFlowCombo, cfg.LyricsFlow);
        SelectComboByTag(LyricsTransitionCombo, cfg.LyricsTransition);
        if (!PixelBarEnums.TryParse<PixelBarTextColor>(cfg.LyricsColor, out _selectedLyricsColor))
            _selectedLyricsColor = PixelBarTextColor.Cyan;
        UpdateLyricsColorDotHighlight();
        LyricsOffsetLabel.Text = FormatOffsetSec(cfg.LyricsOffsetSec);
        ApplyLyricsStyleFromUi(save: false);
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string value)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag as string, value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    private static void SelectComboByContent(System.Windows.Controls.ComboBox combo, string value)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Content as string, value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    private void SelectVoiceProfileInUi(string voiceId)
    {
        bool prev = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            for (int i = 0; i < VoiceProfileCombo.Items.Count; i++)
            {
                if (VoiceProfileCombo.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag as string, voiceId, StringComparison.OrdinalIgnoreCase))
                {
                    VoiceProfileCombo.SelectedIndex = i;
                    return;
                }
            }
            if (VoiceProfileCombo.Items.Count > 0) VoiceProfileCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressUiEvents = prev;
        }
    }

    // ==================== Zero-Lag Coalesced APO Pipeline ====================

    private void EnqueueFastApoPush(EqProfile profile)
    {
        var snap = profile.Clone();
        snap.SyncHardwareEq = false;
        lock (_apoPumpLock)
        {
            _pendingApoProfile = snap;
            if (!_apoPumpRunning)
            {
                _apoPumpRunning = true;
                _ = Task.Run(RunApoPump);
            }
        }

        _jsonSaveTimer.Stop();
        _jsonSaveTimer.Start();
    }

    private void RunApoPump()
    {
        while (true)
        {
            EqProfile? next;
            lock (_apoPumpLock)
            {
                next = _pendingApoProfile;
                _pendingApoProfile = null;
                if (next is null)
                {
                    _apoPumpRunning = false;
                    return;
                }
            }
            _controller.PushSoftwareEqFast(next, saveJson: false, fromSlider: true);
        }
    }

    // ==================== Presets, Custom Presets, A/B & Macro Tone ====================

    private void ApplyPresetInstant(string presetKey)
    {
        var preset = EqPresets.FindByName(presetKey);
        if (preset is null) return;
        ApplyEqProfileInstant(preset);
    }

    private void ApplyCustomPreset(string presetName)
    {
        var preset = _controller.ApoClient.LoadCustomPresets()
            .FirstOrDefault(p => p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase));
        if (preset is null) return;
        ApplyEqProfileInstant(preset);
    }

    private void ApplyEqProfileInstant(EqProfile profile)
    {
        _suppressUiEvents = true;
        try
        {
            _controller.CurrentEq.Name = profile.Name;
            _controller.CurrentEq.Description = profile.Description;
            _controller.CurrentEq.Enabled = true;
            _controller.CurrentEq.PreampDb = profile.PreampDb;
            _controller.CurrentEq.SyncHardwareEq = false;
            for (int i = 0; i < Math.Min(_swSliders.Count, profile.Bands.Count); i++)
            {
                float g = profile.Bands[i].GainDb;
                _controller.CurrentEq.Bands[i].GainDb = g;
                _swSliders[i].Slider.Value = g;
                _swSliders[i].ValueText.Text = FormatDb(g);
            }
            EqEnabledCheck.IsChecked = true;
            PreampSlider.Value = profile.PreampDb;
            PreampLabel.Text = $"{profile.PreampDb:+0.0;-0.0;0.0} dB";
            SnapshotMacroBase(_controller.CurrentEq);
            ResetMacroSlidersOnly();
            SaveActiveAbSlot();
            UpdatePresetChipHighlight(profile.Name);
            RefreshDynamicLabelColors();
        UpdateLightModeHighlight();
        UpdateCategoryButtonHighlight();
            EqCurve.SetProfile(_controller.CurrentEq, animate: true);
        }
        finally
        {
            _suppressUiEvents = false;
        }

        EnqueueFastApoPush(_controller.CurrentEq);
    }

    private void CustomPresetNameBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; ConfirmSavePreset_Click(sender, e); }
        else if (e.Key == Key.Escape) { e.Handled = true; SavePresetDrawer.Visibility = Visibility.Collapsed; }
    }

    private void ConfirmSavePreset_Click(object sender, RoutedEventArgs e)
    {
        string name = CustomPresetNameBox.Text.Trim();
        if (string.IsNullOrEmpty(name)) return;
        var clone = _controller.CurrentEq.Clone();
        clone.Name = name;
        clone.Description = $"自定义预设 · {DateTime.Now:MM-dd HH:mm}";
        _controller.ApoClient.SaveCustomPreset(clone);
        _controller.CurrentEq.Name = name;
        SavePresetDrawer.Visibility = Visibility.Collapsed;
        BuildPresetButtons();
        UpdatePresetChipHighlight(name);
    }

    private void CancelSavePreset_Click(object sender, RoutedEventArgs e) => SavePresetDrawer.Visibility = Visibility.Collapsed;

    private void SaveActiveAbSlot()
    {
        if (_activeIsSlotB) _slotB = _controller.CurrentEq.Clone();
        else _slotA = _controller.CurrentEq.Clone();
    }

    private void SlotA_Click(object sender, RoutedEventArgs e)
    {
        if (!_activeIsSlotB) return;
        _slotB = _controller.CurrentEq.Clone();
        _activeIsSlotB = false;
        UpdateAbButtonsUi();
        ApplyEqProfileInstant(_slotA);
    }

    private void SlotB_Click(object sender, RoutedEventArgs e)
    {
        if (_activeIsSlotB) return;
        _slotA = _controller.CurrentEq.Clone();
        _activeIsSlotB = true;
        UpdateAbButtonsUi();
        ApplyEqProfileInstant(_slotB);
    }

    private void CopyToB_Click(object sender, RoutedEventArgs e)
    {
        _slotB = _controller.CurrentEq.Clone();
        AppendAssistantMessage("已将当前 EQ 曲线复制到槽位 B，可随时点 A / B 盲听对比。");
    }

    private void UpdateAbButtonsUi()
    {
        var active = (Style)FindResource("PresetChipActive");
        var normal = (Style)FindResource("PresetChip");
        SlotABtn.Style = _activeIsSlotB ? normal : active;
        SlotBBtn.Style = _activeIsSlotB ? active : normal;
    }

    private void SnapshotMacroBase(EqProfile eq)
    {
        for (int i = 0; i < 10 && i < eq.Bands.Count; i++)
            _macroBaseGains[i] = eq.Bands[i].GainDb;
    }

    private void ResetMacroSlidersOnly()
    {
        bool prev = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            if (MacroBassSlider is null) return;
            MacroBassSlider.Value = 0; MacroBassLabel.Text = "0.0";
            MacroVocalSlider.Value = 0; MacroVocalLabel.Text = "0.0";
            MacroAirSlider.Value = 0; MacroAirLabel.Text = "0.0";
            MacroLoudnessSlider.Value = 0; MacroLoudnessLabel.Text = "0.0";
        }
        finally { _suppressUiEvents = prev; }
    }

    private void MacroTone_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || _controller is null || MacroBassSlider is null) return;
        float bass = (float)MacroBassSlider.Value;
        float vocal = (float)MacroVocalSlider.Value;
        float air = (float)MacroAirSlider.Value;
        float loud = (float)MacroLoudnessSlider.Value;

        MacroBassLabel.Text = FormatDb(bass);
        MacroVocalLabel.Text = FormatDb(vocal);
        MacroAirLabel.Text = FormatDb(air);
        MacroLoudnessLabel.Text = FormatDb(loud);

        // Perceptually weighted 10-band deltas (32,64,125,250,500,1k,2k,4k,8k,16k)
        float[] deltas =
        {
            bass + loud * 0.65f,
            bass * 0.90f + loud * 0.55f,
            bass * 0.50f + loud * 0.25f,
            bass * 0.15f - vocal * 0.20f,
            vocal * 0.35f,
            vocal * 0.85f,
            vocal * 0.95f,
            vocal * 0.45f + air * 0.45f,
            air * 0.90f + loud * 0.40f,
            air * 1.00f + loud * 0.55f
        };

        _suppressUiEvents = true;
        try
        {
            for (int i = 0; i < 10 && i < _swSliders.Count; i++)
            {
                float g = (float)Math.Round(Math.Clamp(_macroBaseGains[i] + deltas[i], -12f, 12f), 1);
                _controller.CurrentEq.Bands[i].GainDb = g;
                _swSliders[i].Slider.Value = g;
                _swSliders[i].ValueText.Text = FormatDb(g);
            }
            _controller.CurrentEq.ApplyAutoPreamp();
            PreampSlider.Value = _controller.CurrentEq.PreampDb;
            PreampLabel.Text = $"{_controller.CurrentEq.PreampDb:+0.0;-0.0;0.0} dB";
            SaveActiveAbSlot();
            RefreshDynamicLabelColors();
        UpdateLightModeHighlight();
        UpdateCategoryButtonHighlight();
            EqCurve.SetProfile(_controller.CurrentEq, animate: false);
        }
        finally { _suppressUiEvents = false; }

        EnqueueFastApoPush(_controller.CurrentEq);
    }

    private void ResetMacroTone_Click(object sender, RoutedEventArgs e)
    {
        ResetMacroSlidersOnly();
        _suppressUiEvents = true;
        try
        {
            for (int i = 0; i < 10 && i < _swSliders.Count; i++)
            {
                float g = _macroBaseGains[i];
                _controller.CurrentEq.Bands[i].GainDb = g;
                _swSliders[i].Slider.Value = g;
                _swSliders[i].ValueText.Text = FormatDb(g);
            }
            _controller.CurrentEq.ApplyAutoPreamp();
            PreampSlider.Value = _controller.CurrentEq.PreampDb;
            PreampLabel.Text = $"{_controller.CurrentEq.PreampDb:+0.0;-0.0;0.0} dB";
            RefreshDynamicLabelColors();
        UpdateLightModeHighlight();
        UpdateCategoryButtonHighlight();
            EqCurve.SetProfile(_controller.CurrentEq, animate: true);
        }
        finally { _suppressUiEvents = false; }

        EnqueueFastApoPush(_controller.CurrentEq);
    }

    // ==================== UI Sync & Status ====================

    private void SyncUiFromController()
    {
        _suppressUiEvents = true;
        try
        {
            var eq = _controller.CurrentEq;
            for (int i = 0; i < Math.Min(_swSliders.Count, eq.Bands.Count); i++)
            {
                float g = eq.Bands[i].GainDb;
                _swSliders[i].Slider.Value = g;
                _swSliders[i].ValueText.Text = FormatDb(g);
            }
            SnapshotMacroBase(eq);
            ResetMacroSlidersOnly();
            UpdatePresetChipHighlight(eq.Name);
            EqEnabledCheck.IsChecked = eq.Enabled;
            LimiterCheck.IsChecked = eq.LimiterEnabled;
            PreampSlider.Value = eq.PreampDb;
            PreampLabel.Text = $"{eq.PreampDb:+0.0;-0.0;0.0} dB";

            SyncHardwareVolumeOnlyLocked();
            RefreshDynamicLabelColors();
        UpdateLightModeHighlight();
        UpdateCategoryButtonHighlight();
            EqCurve.SetProfile(eq, animate: true);
        }
        finally { _suppressUiEvents = false; }
    }

    private void SyncHardwareVolumeOnly()
    {
        _suppressUiEvents = true;
        try { SyncHardwareVolumeOnlyLocked(); }
        finally { _suppressUiEvents = false; }
    }

    private void SyncHardwareVolumeOnlyLocked()
    {
        if (_controller.LastVolume.HasValue)
        {
            MasterVolumeSlider.Value = _controller.LastVolume.Value;
            MasterVolumeLabel.Text = _controller.LastVolume.Value.ToString();
        }
        else
        {
            MasterVolumeLabel.Text = "--";
        }

        HwDot.Foreground = _controller.IsHardwareConnected
            ? new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58))
            : new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93));
        HwDot.ToolTip = _controller.IsHardwareConnected
            ? $"已连接 {_controller.HardwareProductName}"
            : "未检测到 USB 音箱";
    }

    private void UpdatePresetChipHighlight(string activeName)
    {
        var activeStyle = (Style)FindResource("PresetChipActive");
        var normalStyle = (Style)FindResource("PresetChip");
        string? matchedLabel = null;
        foreach (var btn in _presetButtons)
        {
            bool match = btn.Tag is string key && key.Equals(activeName, StringComparison.OrdinalIgnoreCase);
            btn.Style = match ? activeStyle : normalStyle;
            if (match && btn.Content is string lbl) matchedLabel = lbl;
        }
        if (ActivePresetBadge is not null)
        {
            ActivePresetBadge.Text = matchedLabel ??
                (activeName.Equals("AI-Tuned", StringComparison.OrdinalIgnoreCase) ? "AI 精调"
                : activeName.StartsWith("auto-", StringComparison.OrdinalIgnoreCase) ? _controller.CurrentEq.Description.Split('—')[0].Trim()
                : "自定义");
        }
    }

    private void RefreshStatusIndicators()
    {
        var apo = _controller.ApoClient.GetRuntimeStatus();
        _apoAttached = apo.AttachedToPixelBar;

        if (apo.IsProcessingLive)
        {
            ApoStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58));
            ApoStatusCompact.Text = $"APO 运行中 · {apo.SampleRate / 1000:0.#}kHz";
            ApoActionBtn.Content = "卸载 APO";
        }
        else if (apo.AttachedToPixelBar)
        {
            ApoStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF));
            ApoStatusCompact.Text = "APO 已挂载 · 待播放";
            ApoActionBtn.Content = "卸载 APO";
        }
        else
        {
            ApoStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A));
            ApoStatusCompact.Text = "APO 未安装";
            ApoActionBtn.Content = "安装 APO";
        }
    }

    // ==================== QQ Music Auto-Genre Adaptive EQ ====================

    private void AutoGenreEq_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _autoGenreEq is null) return;
        bool on = AutoGenreEqCheck.IsChecked == true;
        AutoGenreRefreshBtn.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _assistant.Config.AutoGenreEqEnabled = on;
        try { _assistant.Config.SaveSettings(); } catch { }
        _autoGenreEq.SetEnabled(on);
    }

    private void AutoGenreRefresh_Click(object sender, RoutedEventArgs e)
    {
        _autoGenreEq.ForceRefreshNow();
    }

    private void UpdateAutoGenreUi(AutoGenreEqStatus st)
    {
        if (!st.Enabled)
        {
            AutoGenrePill.Visibility = Visibility.Collapsed;
            AutoGenreRefreshBtn.Visibility = Visibility.Collapsed;
            AutoGenreStatusLabel.Text = st.StatusText;
            return;
        }

        AutoGenreRefreshBtn.Visibility = Visibility.Visible;
        if (st.Classification is not null)
        {
            AutoGenrePill.Visibility = Visibility.Visible;
            AutoGenrePillText.Text = st.Classification.DisplayName;
            string song = string.IsNullOrWhiteSpace(st.Artist) ? st.Title : $"{st.Title} · {st.Artist}";
            AutoGenreStatusLabel.Text = $"♪ {song}  ({st.Classification.Reason})";
        }
        else
        {
            AutoGenrePill.Visibility = Visibility.Collapsed;
            AutoGenreStatusLabel.Text = st.StatusText;
        }
    }

    private void ApplyAutoMatchedGenreEq(SongGenreClassification cls, string title, string artist)
    {
        ApplyEqProfileInstant(cls.EqProfile);
        if (ActivePresetBadge is not null)
            ActivePresetBadge.Text = $"智适应 · {cls.DisplayName}";
    }

    // ==================== EQ & Volume Controls ====================

    private void Visualizer_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _audioVisualizer is null) return;
        UpdateVisualizerActiveState();
    }

    private void EqToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _controller is null) return;
        _controller.CurrentEq.Enabled = EqEnabledCheck.IsChecked == true;
        _controller.CurrentEq.LimiterEnabled = LimiterCheck.IsChecked == true;
        EqCurve.SetProfile(_controller.CurrentEq, animate: true);
        EnqueueFastApoPush(_controller.CurrentEq);
    }

    private void Preamp_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || _controller is null) return;
        float p = (float)PreampSlider.Value;
        PreampLabel.Text = $"{p:+0.0;-0.0;0.0} dB";
        _controller.CurrentEq.PreampDb = p;
        EnqueueFastApoPush(_controller.CurrentEq);
    }

    private void AutoPreamp_Click(object sender, RoutedEventArgs e)
    {
        var next = _controller.CurrentEq.Clone();
        next.ApplyAutoPreamp();
        _controller.PushSoftwareEqFast(next, saveJson: true, fromSlider: true);
        SyncUiFromController();
    }

    private void ResetSoftwareEq_Click(object sender, RoutedEventArgs e) => ApplyPresetInstant("flat");

    private void MasterVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        int lvl = (int)Math.Round(MasterVolumeSlider.Value);
        MasterVolumeLabel.Text = lvl.ToString();
        _pendingVolume = lvl;
        _volumeDebounceTimer.Stop();
        _volumeDebounceTimer.Start();
    }

    private async void ApoAction_Click(object sender, RoutedEventArgs e)
    {
        bool install = !_apoAttached;
        ApoActionBtn.IsEnabled = false;
        var (ok, msg) = await Task.Run(() => ApoStateClient.LaunchApoScript(install));
        ApoActionBtn.IsEnabled = true;
        RefreshStatusIndicators();
        if (ok && install) EnqueueFastApoPush(_controller.CurrentEq);
        System.Windows.MessageBox.Show(msg, install ? "安装 APO 驱动" : "卸载 APO 驱动", MessageBoxButton.OK,
            ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    // ==================== Feature 1: Lighting Control (Modes + Swatches + HSV Color Wheel) ====================

    private void UpdateLightModeHighlight()
    {
        if (_lightModeButtons.Count == 0) return;
        var active = (Style)FindResource("PresetChipActive");
        var normal = (Style)FindResource("PresetChip");
        foreach (var (eff, btn) in _lightModeButtons)
            btn.Style = eff == _selectedLightEffect ? active : normal;

        if (LightSpeedRow is not null)
            LightSpeedRow.Opacity = _selectedLightEffect is PixelBarLightEffect.Static or PixelBarLightEffect.Off ? 0.38 : 1.0;
    }

    private void SyncLightingPreviewUi()
    {
        if (AbyssPreviewRing is null || AbyssPreviewGlow is null || AbyssPreviewInner is null) return;

        int bri = LightBrightnessSlider is null ? 80 : (int)Math.Round(LightBrightnessSlider.Value);
        int spd = LightSpeedSlider is null ? 5 : (int)Math.Round(LightSpeedSlider.Value);
        if (LightBrightnessLabel is not null) LightBrightnessLabel.Text = $"{bri}%";
        if (LightSpeedLabel is not null) LightSpeedLabel.Text = $"{spd} 档";

        if (_selectedLightEffect == PixelBarLightEffect.Off)
        {
            AbyssPreviewRing.Stroke = new SolidColorBrush(Color.FromRgb(0x2A, 0x2C, 0x36));
            AbyssPreviewInner.Stroke = new SolidColorBrush(Color.FromRgb(0x1E, 0x20, 0x28));
            AbyssPreviewGlow.Fill = Brushes.Transparent;
            LightColorNameLabel.Text = "氛围灯已关闭";
            LightStatusBadge.Text = "已关闭";
            return;
        }

        byte r = _selectedLightColor.R, g = _selectedLightColor.G, b = _selectedLightColor.B;
        byte glowAlpha = (byte)Math.Clamp(bri * 1.45, 35, 165);
        AbyssPreviewRing.Stroke = new SolidColorBrush(_selectedLightColor);
        AbyssPreviewInner.Stroke = new SolidColorBrush(Color.FromArgb(145, r, g, b));
        AbyssPreviewGlow.Fill = new SolidColorBrush(Color.FromArgb(glowAlpha, r, g, b));

        string colorName = ColorWheelPicker.DescribeColorZh(_selectedLightColor);
        LightColorNameLabel.Text = colorName;
        LightStatusBadge.Text = $"{GetLightModeLabel(_selectedLightEffect)} · {colorName} · {bri}%";
    }

    private static string GetLightModeLabel(PixelBarLightEffect effect) => effect switch
    {
        PixelBarLightEffect.Breathing => "呼吸",
        PixelBarLightEffect.Static => "常亮",
        PixelBarLightEffect.Flow => "流动",
        PixelBarLightEffect.ColorTide => "潮汐",
        PixelBarLightEffect.Ripple => "涟漪",
        PixelBarLightEffect.Dynamic => "动态",
        PixelBarLightEffect.Off => "已关",
        _ => "呼吸"
    };

    private void LightParamSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || _controller is null || LightBrightnessSlider is null) return;
        if (_selectedLightEffect == PixelBarLightEffect.Off)
        {
            _selectedLightEffect = PixelBarLightEffect.Static;
            UpdateLightModeHighlight();
        }
        SyncLightingPreviewUi();
        _lightDebounceTimer.Stop();
        _lightDebounceTimer.Start();
    }

    private void PushSelectedLightToSpeaker()
    {
        var effect = _selectedLightEffect;
        var c = _selectedLightColor;
        byte brightness = (byte)Math.Clamp((int)Math.Round(LightBrightnessSlider.Value), 5, 100);
        byte speed = (byte)Math.Clamp((int)Math.Round(LightSpeedSlider.Value), 1, 10);
        _ = Task.Run(() => _controller.SetAmbientLight(effect, c.R, c.G, c.B, brightness, speed));
    }

    private void TurnOffLight_Click(object sender, RoutedEventArgs e)
    {
        _lightDebounceTimer.Stop();
        _selectedLightEffect = PixelBarLightEffect.Off;
        UpdateLightModeHighlight();
        SyncLightingPreviewUi();
        _ = Task.Run(() => _controller.SetAmbientLight(PixelBarLightEffect.Off, 0, 0, 0, PixelBarLightBrightness.Off, 1));
    }

    // ==================== Feature 2: Pixel-Screen Synced Music Lyrics ====================

    private void UpdateLyricsColorDotHighlight()
    {
        foreach (var (col, btn) in _lyricsColorButtons)
        {
            bool active = col == _selectedLyricsColor;
            btn.Opacity = active ? 1.0 : 0.62;
            btn.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
            btn.RenderTransform = new ScaleTransform(active ? 1.24 : 1.0, active ? 1.24 : 1.0);
        }
    }

    private void LyricsSync_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _screenDashboard is null) return;
        if (LyricsSyncCheck.IsChecked == true)
        {
            _selectedPresetId = "";
            UpdateGalleryCardSelection();
            GalleryActiveLabel.Text = "音乐歌词协同中";
            _screenDashboard.StartLyricsMode();
        }
        else if (_screenDashboard.ActiveMode == PixelScreenMode.Lyrics)
        {
            _screenDashboard.StopActiveMode(restoreClock: true);
        }
    }

    private void LyricsStyle_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _screenDashboard is null) return;
        ApplyLyricsStyleFromUi(save: true);
    }

    private void LyricsOffsetStep_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || !double.TryParse(b.Tag as string, NumberStyles.Float, CultureInfo.InvariantCulture, out double delta))
            return;
        double next = Math.Round(Math.Clamp(_assistant.Config.LyricsOffsetSec + delta, -3.0, 3.0), 1);
        _assistant.Config.LyricsOffsetSec = next;
        LyricsOffsetLabel.Text = FormatOffsetSec(next);
        _screenDashboard.ConfigureLyricsStyle(offsetSec: next);
        try { _assistant.Config.SaveSettings(); } catch { }
    }

    private void ApplyLyricsStyleFromUi(bool save)
    {
        string flowStr = (LyricsFlowCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto";
        string transStr = (LyricsTransitionCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Fade";

        Enum.TryParse<LyricFlowMode>(flowStr, ignoreCase: true, out var flow);
        Enum.TryParse<LyricTransitionStyle>(transStr, ignoreCase: true, out var trans);

        _screenDashboard.ConfigureLyricsStyle(color: _selectedLyricsColor, flow: flow, transition: trans, offsetSec: _assistant.Config.LyricsOffsetSec);

        if (save)
        {
            _assistant.Config.LyricsFlow = flow.ToString();
            _assistant.Config.LyricsTransition = trans.ToString();
            _assistant.Config.LyricsColor = _selectedLyricsColor.ToString();
            try { _assistant.Config.SaveSettings(); } catch { }
        }
    }

    // ==================== Feature 3: TempoHub-Style Personalized Pixel-Screen Visual Gallery ====================

    private void UpdateCategoryButtonHighlight()
    {
        if (_categoryButtons.Count == 0) return;
        var active = (Style)FindResource("PresetChipActive");
        var normal = (Style)FindResource("PresetChip");
        foreach (var (cat, btn) in _categoryButtons)
            btn.Style = cat == _selectedCategory ? active : normal;
    }

    private void UpdateScreenColorDotHighlight()
    {
        foreach (var (col, btn) in _screenColorButtons)
        {
            bool active = col == _selectedGalleryColor;
            btn.Opacity = active ? 1.0 : 0.62;
            btn.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
            btn.RenderTransform = new ScaleTransform(active ? 1.24 : 1.0, active ? 1.24 : 1.0);
        }
    }

    private void ApplyGalleryThemeColorVisuals()
    {
        var ledUiColor = ToUiLedColor(_selectedGalleryColor);
        foreach (var card in _galleryCards)
            card.LedColor = ledUiColor;

        RefreshCustomLedPreview();
    }

    private void RefreshCustomLedPreview()
    {
        if (CustomLedLiveImage is null || ScreenTextBox is null) return;
        string txt = ScreenTextBox.Text.Trim();
        if (string.IsNullOrEmpty(txt)) txt = "HALO PIXELBAR";
        string tag = (ScreenLayoutCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Bitmap";
        bool framed = tag == "BitmapFramed";

        byte[] px = PixelMatrixRenderer.RenderCustomText(txt, framed);
        var ledColor = ToUiLedColor(_selectedGalleryColor);

        int visW = PixelMatrixRenderer.UsableW;
        int ledH = PixelMatrixRenderer.H;
        var wb = new System.Windows.Media.Imaging.WriteableBitmap(visW, ledH, 96, 96, PixelFormats.Bgra32, null);
        var buf = new byte[visW * ledH * 4];
        byte lr = ledColor.R, lg = ledColor.G, lb = ledColor.B;

        for (int y = 0; y < ledH; y++)
        {
            int sr = y * PixelMatrixRenderer.W;
            int dr = y * visW;
            for (int x = 0; x < visW; x++)
            {
                int i = (dr + x) * 4;
                if (px[sr + x] != 0)
                {
                    buf[i] = lb; buf[i + 1] = lg; buf[i + 2] = lr; buf[i + 3] = 255;
                }
                else
                {
                    buf[i] = 9; buf[i + 1] = 6; buf[i + 2] = 5; buf[i + 3] = 255;
                }
            }
        }
        wb.WritePixels(new Int32Rect(0, 0, visW, ledH), buf, visW * 4, 0);
        wb.Freeze();
        CustomLedLiveImage.Source = wb;
    }

    private void SelectPixelCategory(PixelPresetCategory category, bool animate)
    {
        _selectedCategory = category;
        UpdateCategoryButtonHighlight();

        if (category == PixelPresetCategory.Custom)
        {
            PixelGalleryGrid.Visibility = Visibility.Collapsed;
            PixelCustomPanel.Visibility = Visibility.Visible;
            RefreshCustomLedPreview();
            if (animate) AnimateReveal(PixelCustomPanel, null, 0, 180);
            return;
        }

        PixelCustomPanel.Visibility = Visibility.Collapsed;
        PixelGalleryGrid.Visibility = Visibility.Visible;
        PixelGalleryGrid.Children.Clear();
        _galleryCards.Clear();

        var ledColor = ToUiLedColor(_selectedGalleryColor);
        foreach (var preset in PixelScreenCatalog.ByCategory(category))
        {
            var card = new PixelBannerPreviewControl(preset, ledColor)
            {
                Margin = new Thickness(5, 4.5, 5, 4.5),
                IsSelected = string.Equals(preset.Id, _selectedPresetId, StringComparison.Ordinal)
            };
            card.Clicked += OnGalleryPresetClicked;
            PixelGalleryGrid.Children.Add(card);
            _galleryCards.Add(card);
        }

        if (animate) AnimateReveal(PixelGalleryGrid, null, 0, 180);
    }

    private void OnGalleryPresetClicked(PixelScreenPreset preset)
    {
        SetCheckSilently(LyricsSyncCheck, false);
        _selectedPresetId = preset.Id;
        UpdateGalleryCardSelection();
        GalleryActiveLabel.Text = preset.IsNativeHardwareClock
            ? $"已上屏 · {preset.Title}"
            : $"正在写入点阵屏 · {preset.Title}...";
        _screenDashboard.ApplyPreset(preset, _selectedGalleryColor);
    }

    private void UpdateGalleryCardSelection()
    {
        foreach (var card in _galleryCards)
            card.IsSelected = string.Equals(card.Preset.Id, _selectedPresetId, StringComparison.Ordinal);
    }

    private void ScreenTextBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshCustomLedPreview();

    private void CustomLayout_Changed(object sender, SelectionChangedEventArgs e) => RefreshCustomLedPreview();

    private void ScreenTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SendScreenText_Click(sender, e);
        }
    }

    private void SendScreenText_Click(object sender, RoutedEventArgs e)
    {
        string text = ScreenTextBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        SetCheckSilently(LyricsSyncCheck, false);
        _selectedPresetId = "";
        UpdateGalleryCardSelection();
        string tag = (ScreenLayoutCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Bitmap";
        if (tag is "Bitmap" or "BitmapFramed")
        {
            _screenDashboard.SendCustomBitmapText(text, _selectedGalleryColor, framed: tag == "BitmapFramed");
        }
        else
        {
            PixelBarEnums.TryParse<PixelBarLayout>(tag, out var layout);
            _screenDashboard.SendManualText(text, _selectedGalleryColor, layout);
        }
    }

    private void SyncScreenModeToggles(PixelScreenMode mode)
    {
        SetCheckSilently(LyricsSyncCheck, mode == PixelScreenMode.Lyrics);
    }

    private static string FormatOffsetSec(double sec) => sec switch
    {
        > 0.05 => $"+{sec:0.0}s",
        < -0.05 => $"{sec:0.0}s",
        _ => "0.0s"
    };

    private void SetCheckSilently(System.Windows.Controls.CheckBox cb, bool value)
    {
        bool prev = _suppressUiEvents;
        _suppressUiEvents = true;
        try { cb.IsChecked = value; }
        finally { _suppressUiEvents = prev; }
    }

    private void UpdateLedPreviewUi(ScreenPreviewState state)
    {
        PixelScreenModeBadge.Text = state.ModeBadge;
        string nextText = string.IsNullOrWhiteSpace(state.Text) ? " " : state.Text;
        var uiCol = ToUiLedColor(state.Color);
        var fg = new SolidColorBrush(uiCol);

        void ApplyVisual()
        {
            LedPreviewText.Text = nextText;
            LedPreviewText.Foreground = fg;
            if (LedPreviewText.Effect is System.Windows.Media.Effects.DropShadowEffect glow)
                glow.Color = uiCol;
            if (!state.IsLyricUpdate)
            {
                LedPreviewSub.Text = state.ModeBadge switch
                {
                    "经典时钟" or "经典像素时钟" => "当前展示音箱原生时钟 · 开启右上角「同步」即可显示实时歌词",
                    _ => $"当前个性化方案：{state.ModeBadge}"
                };
            }
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        switch (state.Transition)
        {
            case LyricTransitionStyle.Instant:
                LedPreviewText.BeginAnimation(OpacityProperty, null);
                LedPreviewShift.BeginAnimation(TranslateTransform.XProperty, null);
                LedPreviewShift.BeginAnimation(TranslateTransform.YProperty, null);
                LedPreviewText.Opacity = 1;
                LedPreviewShift.X = 0;
                LedPreviewShift.Y = 0;
                ApplyVisual();
                break;

            case LyricTransitionStyle.SlideUp:
                ApplyVisual();
                LedPreviewShift.X = 0;
                LedPreviewShift.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
                LedPreviewText.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
                break;

            case LyricTransitionStyle.SlideHorizontal:
                ApplyVisual();
                LedPreviewShift.Y = 0;
                double startX = state.Layout == PixelBarLayout.ScrollLeftToRight ? -38 : 38;
                LedPreviewShift.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(startX, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease });
                LedPreviewText.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.15, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
                break;

            default: // LyricTransitionStyle.Fade — smooth fade-out -> swap -> fade-in (guarded against overlapping animations)
                long seq = ++_ledAnimSeq;
                var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(100));
                fadeOut.Completed += (_, _) =>
                {
                    if (_ledAnimSeq != seq) return;
                    ApplyVisual();
                    LedPreviewShift.X = 0;
                    LedPreviewShift.Y = 0;
                    LedPreviewText.BeginAnimation(OpacityProperty,
                        new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
                };
                LedPreviewText.BeginAnimation(OpacityProperty, fadeOut);
                break;
        }
    }

    private void UpdateLyricsSnapshotUi(NowPlayingSnapshot snap)
    {
        if (_screenDashboard.ActiveMode != PixelScreenMode.Lyrics) return;
        if (!snap.HasMedia)
        {
            NowPlayingTrackLabel.Text = "当前未检测到播放中的音乐";
            NowPlayingNextLabel.Text = "请打开网易云 / QQ音乐 / Spotify / 浏览器播放歌曲";
            LedPreviewSub.Text = "等待媒体播放...";
            return;
        }

        string statusIcon = snap.IsPlaying ? "▶" : "⏸";
        string srcTag = string.IsNullOrEmpty(snap.LyricSource) ? "" : $" [{snap.LyricSource}]";
        NowPlayingTrackLabel.Text = string.IsNullOrWhiteSpace(snap.Artist)
            ? $"{statusIcon} {snap.Title}{srcTag}"
            : $"{statusIcon} {snap.Title} · {snap.Artist}{srcTag}";
        NowPlayingNextLabel.Text = string.IsNullOrWhiteSpace(snap.NextLine)
            ? (snap.HasSyncedLyrics ? "歌词同步中" : "已显示歌曲标题")
            : $"下一句：{snap.NextLine}";
        LedPreviewSub.Text = NowPlayingTrackLabel.Text;
    }

    // ==================== AI Assistant & Voice ====================

    private void ToggleSettings_Click(object sender, RoutedEventArgs e)
    {
        if (AiSettingsPanel.Visibility == Visibility.Visible)
        {
            AiSettingsPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            AiSettingsPanel.Visibility = Visibility.Visible;
            AnimateReveal(AiSettingsPanel, SettingsShift, fromY: -8, durationMs: 200);
        }
    }

    private void VoiceWake_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _smartSpeaker is null) return;
        bool enable = VoiceWakeCheck.IsChecked == true;
        if (enable && !_smartSpeaker.ModelsAvailable)
        {
            VoiceWakeCheck.IsChecked = false;
            AppendAssistantMessage("未找到本地 Sherpa-ONNX 语音模型目录（models\\sherpa）。");
            return;
        }
        _assistant.Config.VoiceWakeEnabled = enable;
        _assistant.Config.SaveSettings();
        _ = Task.Run(() =>
        {
            try { _smartSpeaker.SetWakeEnabled(enable); }
            catch (Exception ex) { Dispatcher.BeginInvoke(() => AppendAssistantMessage($"语音唤醒启动失败：{ex.Message}")); }
        });
    }

    private void SpeakReply_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _smartSpeaker is null) return;
        bool speak = SpeakReplyCheck.IsChecked == true;
        _smartSpeaker.SpeakReplies = speak;
        _assistant.Config.SpeakVoiceReplies = speak;
        _assistant.Config.SaveSettings();
        if (!speak) _smartSpeaker.StopSpeaking();
    }

    private void VoiceProfile_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _smartSpeaker is null) return;
        if (VoiceProfileCombo.SelectedItem is ComboBoxItem item && item.Tag is string voiceId)
        {
            _assistant.Config.TtsVoice = voiceId;
            _assistant.Config.SaveSettings();
            _smartSpeaker.ApplyVoiceConfig(_assistant.Config);
        }
    }

    private async void PreviewVoice_Click(object sender, RoutedEventArgs e)
    {
        if (_smartSpeaker is null || !_smartSpeaker.Tts.ModelAvailable) return;
        PreviewVoiceBtn.IsEnabled = false;
        try { await _smartSpeaker.PreviewCurrentVoiceAsync(); }
        finally { PreviewVoiceBtn.IsEnabled = true; }
    }

    private void TtsSpeed_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _smartSpeaker is null) return;
        if (TtsSpeedCombo.SelectedItem is ComboBoxItem item &&
            float.TryParse(item.Tag as string, NumberStyles.Float, CultureInfo.InvariantCulture, out float spd))
        {
            _assistant.Config.TtsSpeed = spd;
            _assistant.Config.SaveSettings();
            _smartSpeaker.ApplyVoiceConfig(_assistant.Config);
        }
    }

    private void MicListen_Click(object sender, RoutedEventArgs e)
    {
        if (!_smartSpeaker.ModelsAvailable)
        {
            AppendAssistantMessage("未找到本地语音模型（models\\sherpa）。");
            return;
        }
        _ = Task.Run(() =>
        {
            try { _smartSpeaker.ToggleManualListen(); }
            catch (Exception ex) { Dispatcher.BeginInvoke(() => AppendAssistantMessage($"麦克风启动失败：{ex.Message}")); }
        });
    }

    private void OnMicLevelChanged(float rms)
    {
        if (_smartSpeaker.VoiceEngine.State != VoiceEngineState.CapturingCommand) return;
        long now = Environment.TickCount64;
        if (now - _lastOrbLevelTick < 42) return;
        _lastOrbLevelTick = now;

        double boost = Math.Clamp(rms * 3.8, 0.0, 0.55);
        Dispatcher.BeginInvoke(() =>
        {
            var dur = TimeSpan.FromMilliseconds(90);
            VoiceOrbHaloScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.12 + boost, dur));
            VoiceOrbHaloScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.12 + boost, dur));
            VoiceOrbCoreScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0 + boost * 0.45, dur));
            VoiceOrbCoreScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0 + boost * 0.45, dur));
        });
    }

    private void SetOrbPulse(bool active, double haloTo = 1.32, double durationSec = 1.15)
    {
        if (active == _orbPulsing && active) return;
        _orbPulsing = active;

        _orbPulseStoryboard?.Stop(this);
        _orbPulseStoryboard = null;

        if (!active)
        {
            var settle = TimeSpan.FromMilliseconds(220);
            VoiceOrbHaloScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, settle));
            VoiceOrbHaloScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, settle));
            VoiceOrbCoreScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, settle));
            VoiceOrbCoreScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, settle));
            VoiceOrbHalo.BeginAnimation(OpacityProperty, new DoubleAnimation(0.22, settle));
            return;
        }

        var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever, AutoReverse = true };
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        var dur = TimeSpan.FromSeconds(durationSec);

        var sx = new DoubleAnimation(1.0, haloTo, dur) { EasingFunction = ease };
        Storyboard.SetTarget(sx, VoiceOrbHalo);
        Storyboard.SetTargetProperty(sx, new PropertyPath("(UIElement.RenderTransform).(ScaleTransform.ScaleX)"));
        sb.Children.Add(sx);

        var sy = new DoubleAnimation(1.0, haloTo, dur) { EasingFunction = ease };
        Storyboard.SetTarget(sy, VoiceOrbHalo);
        Storyboard.SetTargetProperty(sy, new PropertyPath("(UIElement.RenderTransform).(ScaleTransform.ScaleY)"));
        sb.Children.Add(sy);

        var op = new DoubleAnimation(0.28, 0.78, dur) { EasingFunction = ease };
        Storyboard.SetTarget(op, VoiceOrbHalo);
        Storyboard.SetTargetProperty(op, new PropertyPath(OpacityProperty));
        sb.Children.Add(op);

        _orbPulseStoryboard = sb;
        sb.Begin(this, isControllable: true);
    }

    private void UpdateVoiceUi(VoiceUiStatus status)
    {
        var cfg = _assistant.Config;
        string model = cfg.IsConfigured ? cfg.LlmModel : "离线规则";
        AiModelBadge.Text = $"{status.BadgeText} · {model}";

        if (status.IsSpeaking)
        {
            VoiceStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF));
            MicListenBtn.Content = "⏹";
            MicListenBtn.Style = (Style)FindResource("PrimaryBtn");
            SetOrbPulse(true, haloTo: 1.42, durationSec: 0.65);
        }
        else if (status.EngineState == VoiceEngineState.CapturingCommand)
        {
            VoiceStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A));
            MicListenBtn.Content = "●";
            MicListenBtn.Style = (Style)FindResource("PrimaryBtn");
            SetOrbPulse(false);
            VoiceOrbHalo.BeginAnimation(OpacityProperty, new DoubleAnimation(0.72, TimeSpan.FromMilliseconds(160)));
        }
        else if (status.EngineState == VoiceEngineState.IdleWakeListening)
        {
            VoiceStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58));
            MicListenBtn.Content = "🎤";
            MicListenBtn.Style = (Style)FindResource("GhostBtn");
            SetOrbPulse(true, haloTo: 1.24, durationSec: 1.65);
        }
        else
        {
            VoiceStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x6E, 0x72, 0x80));
            MicListenBtn.Content = "🎤";
            MicListenBtn.Style = (Style)FindResource("GhostBtn");
            SetOrbPulse(false);
        }
    }

    private void SaveAiSettings_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _assistant.Config;
        cfg.SaveSettings(ApiUrlBox.Text, ApiModelBox.Text, ApiKeyBox.Password);
        ApiKeyBox.Clear();
        _assistant.ReloadConfig(cfg);
        InitSettingsInputs();
        AiSettingsPanel.Visibility = Visibility.Collapsed;
        AppendAssistantMessage($"设置已更新（{cfg.LlmModel}）。");
    }

    private void ClearChat_Click(object sender, RoutedEventArgs e)
    {
        _assistant.ResetConversation();
        ChatMessagesPanel.Children.Clear();
        AppendAssistantMessage("对话已清空。");
    }

    private void QuickPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Content is string prompt)
        {
            ChatInputBox.Text = prompt;
            _ = SendCurrentChatAsync();
        }
    }

    private void ChatInputBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = SendCurrentChatAsync();
        }
    }

    private void SendChat_Click(object sender, RoutedEventArgs e) => _ = SendCurrentChatAsync();

    private async Task SendCurrentChatAsync()
    {
        string text = ChatInputBox.Text.Trim();
        if (string.IsNullOrEmpty(text) || !SendChatBtn.IsEnabled) return;

        ChatInputBox.Clear();
        AppendUserMessage(text);
        SendChatBtn.IsEnabled = false;
        SendChatBtn.Content = "...";

        try
        {
            var result = await _assistant.AskAsync(text);
            AppendAssistantMessage(result.ReplyText);
        }
        catch (Exception ex)
        {
            AppendAssistantMessage($"出错了：{ex.Message}");
        }
        finally
        {
            SendChatBtn.IsEnabled = true;
            SendChatBtn.Content = "发送";
        }
    }

    private void AppendUserMessage(string text)
    {
        var shift = new TranslateTransform(0, 10);
        var bubble = new Border
        {
            Background = new LinearGradientBrush(Color.FromRgb(0x0A, 0x84, 0xFF), Color.FromRgb(0x00, 0x6F, 0xE6), 45),
            CornerRadius = new CornerRadius(15, 15, 4, 15),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(40, 4, 2, 5),
            HorizontalAlignment = HorizontalAlignment.Right,
            RenderTransform = shift,
            Child = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.White, FontSize = 13, LineHeight = 19 }
        };
        ChatMessagesPanel.Children.Add(bubble);
        AnimateReveal(bubble, shift, fromY: 10, durationMs: 210);
        ChatScrollViewer.ScrollToEnd();
    }

    private void AppendToolBadge(ToolExecutionEvent ev)
    {
        var badge = new TextBlock
        {
            Text = $"• {ev.ResultSummary}",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.5,
            Margin = new Thickness(6, 2, 8, 3)
        };
        if (ev.Success)
            badge.SetResourceReference(TextBlock.ForegroundProperty, "AccentText");
        else
            badge.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
        ChatMessagesPanel.Children.Add(badge);
        AnimateReveal(badge, null, 0, 180);
        ChatScrollViewer.ScrollToEnd();
    }

    private void AppendAssistantMessage(string text)
    {
        var shift = new TranslateTransform(0, 10);
        var tb = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 20 };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        var bubble = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(15, 15, 15, 4),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(2, 4, 20, 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            RenderTransform = shift,
            Child = tb
        };
        bubble.SetResourceReference(Border.BackgroundProperty, "AssistantBubbleBg");
        bubble.SetResourceReference(Border.BorderBrushProperty, "AssistantBubbleBorder");
        ChatMessagesPanel.Children.Add(bubble);
        AnimateReveal(bubble, shift, fromY: 10, durationMs: 220);
        ChatScrollViewer.ScrollToEnd();
    }

    // ==================== System Tray ====================

    private NotifyIcon CreateTrayIcon()
    {
        var icon = new NotifyIcon
        {
            Icon = CreateProgrammaticIcon(),
            Text = "Halo PixelBar EQ Studio",
            Visible = true
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("打开控制面板", null, (_, _) => ShowMainWindow());
        menu.Items.Add(new ToolStripSeparator());

        var presetMenu = new ToolStripMenuItem("快速切换 EQ 预设");
        foreach (var p in EqPresets.BuiltIns)
        {
            string name = p.Name;
            string label = p.Description.Split('—')[0].Trim();
            presetMenu.DropDownItems.Add(label, null, (_, _) => Dispatcher.BeginInvoke(() => ApplyPresetInstant(name)));
        }
        menu.Items.Add(presetMenu);

        menu.Items.Add("开关 EQ (启用/直通)", null, (_, _) => Dispatcher.BeginInvoke(() =>
        {
            var next = _controller.CurrentEq.Clone();
            next.Enabled = !next.Enabled;
            _controller.PushSoftwareEqFast(next, saveJson: true, fromSlider: true);
            SyncUiFromController();
        }));

        menu.Items.Add("开关语音唤醒「小再」", null, (_, _) => Dispatcher.BeginInvoke(() =>
        {
            VoiceWakeCheck.IsChecked = !(VoiceWakeCheck.IsChecked == true);
        }));

        menu.Items.Add("开关 QQ 音乐智适应 EQ", null, (_, _) => Dispatcher.BeginInvoke(() =>
        {
            AutoGenreEqCheck.IsChecked = !(AutoGenreEqCheck.IsChecked == true);
        }));

        menu.Items.Add("开关实时音乐歌词", null, (_, _) => Dispatcher.BeginInvoke(() =>
        {
            LyricsSyncCheck.IsChecked = !(LyricsSyncCheck.IsChecked == true);
        }));

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitFromTrayMenu());

        icon.ContextMenuStrip = menu;
        icon.DoubleClick += (_, _) => ShowMainWindow();
        return icon;
    }

    private static Icon CreateProgrammaticIcon()
    {
        try
        {
            string icoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "pixelbar.ico");
            if (System.IO.File.Exists(icoPath))
                return new Icon(icoPath, new System.Drawing.Size(32, 32));
        }
        catch { }

        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.Clear(System.Drawing.Color.FromArgb(0, 0, 0));
        using var brush = new SolidBrush(System.Drawing.Color.FromArgb(10, 132, 255));
        g.FillRectangle(brush, 5, 14, 5, 13);
        g.FillRectangle(brush, 13, 6, 5, 21);
        g.FillRectangle(brush, 21, 10, 5, 17);
        return System.Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    internal void ShowMainWindow()
    {
        Dispatcher.Invoke(() =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            UpdateVisualizerActiveState();
        });
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Strict rule: clicking X (or Alt+F4) ONLY hides to system tray; exit is ONLY permitted from Tray menu.
        if (!_allowTrayExit)
        {
            e.Cancel = true;
            Hide();
            UpdateVisualizerActiveState();
            return;
        }
        base.OnClosing(e);
    }

    private void ExitFromTrayMenu()
    {
        _allowTrayExit = true;
        _statusTimer.Stop();
        _lightDebounceTimer.Stop();
        _galleryClockTimer.Stop();
        _smartSpeaker.VoiceEngine.MicLevelChanged -= OnMicLevelChanged;
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _autoGenreEq.Dispose();
        _screenDashboard.Dispose();
        _audioVisualizer.Dispose();
        _smartSpeaker.Dispose();
        _assistant.Dispose();
        _controller.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    private static string FormatDb(double db) => db > 0.05 ? $"+{db:0.0}" : $"{db:0.0}";
}
