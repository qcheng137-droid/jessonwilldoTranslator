using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows;
using QuickLensTranslator.Native;
using QuickLensTranslator.Services;
using QuickLensTranslator.UI;
using Forms = System.Windows.Forms;

namespace QuickLensTranslator;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = "QuickLensTranslator_SingleInstance_v1";

    private Mutex? _singleInstanceMutex;
    private SettingsService? _settingsService;
    private GlobalInputHook? _inputHook;
    private TextCaptureService? _captureService;
    private TranslationService? _translationService;
    private TtsService? _ttsService;
    private TranslationBubbleWindow? _bubbleWindow;
    private SelectionOverlayWindow? _overlayWindow;
    private TranslationCoordinator? _coordinator;
    private SettingsWindow? _settingsWindow;
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _autoSelectMenuItem;
    private Forms.ToolStripMenuItem? _autoStartMenuItem;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "QuickLens 桌面翻译已在后台运行，请在电脑右下角系统托盘中查看。",
                "QuickLens 桌面翻译",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _settingsService = new SettingsService();
        _inputHook = new GlobalInputHook();
        _captureService = new TextCaptureService();
        _translationService = new TranslationService();
        _ttsService = new TtsService();
        _bubbleWindow = new TranslationBubbleWindow();
        _overlayWindow = new SelectionOverlayWindow();

        _coordinator = new TranslationCoordinator(
            _settingsService,
            _inputHook,
            _captureService,
            _translationService,
            _ttsService,
            _bubbleWindow,
            _overlayWindow,
            OpenSettings);

        InitializeTrayIcon();
        _inputHook.Start();

        _settingsService.SettingsChanged += _ => SyncTrayMenuState();

        if (_settingsService.Current.IsFirstRun || !_settingsService.Current.HasApiKey)
        {
            OpenSettings();
        }
    }

    private void InitializeTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();

        var openSettingsItem = new Forms.ToolStripMenuItem("设置 / API Key...");
        openSettingsItem.Click += (_, _) => Dispatcher.Invoke(OpenSettings);

        _autoSelectMenuItem = new Forms.ToolStripMenuItem("划词松开直接翻译")
        {
            CheckOnClick = true
        };
        _autoSelectMenuItem.Click += (_, _) =>
        {
            if (_settingsService is null) return;
            var updated = _settingsService.Current.Clone();
            updated.AutoTranslateOnMouseSelect = _autoSelectMenuItem.Checked;
            _settingsService.Save(updated);
        };

        _autoStartMenuItem = new Forms.ToolStripMenuItem("开机自动启动")
        {
            CheckOnClick = true
        };
        _autoStartMenuItem.Click += (_, _) =>
        {
            if (_settingsService is null) return;
            var updated = _settingsService.Current.Clone();
            updated.AutoStartWithWindows = _autoStartMenuItem.Checked;
            _settingsService.Save(updated);
        };

        var exitItem = new Forms.ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => Dispatcher.Invoke(Shutdown);

        menu.Items.Add(openSettingsItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_autoSelectMenuItem);
        menu.Items.Add(_autoStartMenuItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = CreateTrayIcon(),
            Text = "QuickLens 桌面翻译（按住快捷键指哪翻哪）",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(OpenSettings);

        SyncTrayMenuState();
    }

    private void SyncTrayMenuState()
    {
        if (_settingsService is null) return;
        if (_autoSelectMenuItem is not null)
        {
            _autoSelectMenuItem.Checked = _settingsService.Current.AutoTranslateOnMouseSelect;
        }
        if (_autoStartMenuItem is not null)
        {
            _autoStartMenuItem.Checked = _settingsService.Current.AutoStartWithWindows;
        }
    }

    private void OpenSettings()
    {
        if (_settingsService is null || _translationService is null) return;

        if (_settingsWindow is not null && _settingsWindow.IsVisible)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_settingsService, _translationService);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private static Icon CreateTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(Color.FromArgb(37, 99, 235));
            g.FillEllipse(bgBrush, 2, 2, 28, 28);

            using var font = new Font("Segoe UI", 14, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(Color.White);
            var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            };
            g.DrawString("译", font, textBrush, new RectangleF(1, 2, 30, 29), sf);
        }

        var hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _inputHook?.Dispose();
        _coordinator?.Dispose();
        _ttsService?.Dispose();
        _translationService?.Dispose();

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }

        _bubbleWindow?.Close();
        _overlayWindow?.Close();
        _singleInstanceMutex?.Dispose();

        base.OnExit(e);
    }
}
