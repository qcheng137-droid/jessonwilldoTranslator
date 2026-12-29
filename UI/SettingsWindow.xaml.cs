using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Navigation;
using QuickLensTranslator.Models;
using QuickLensTranslator.Services;
using Color = System.Windows.Media.Color;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace QuickLensTranslator.UI;

public partial class SettingsWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly TranslationService _translationService;
    private bool _isLoading;
    private bool _isKeyVisible;
    private CancellationTokenSource? _testCts;

    private sealed record OptionItem<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    internal SettingsWindow(SettingsService settingsService, TranslationService translationService)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _translationService = translationService;

        InitializeOptions();
        LoadFromSettings(_settingsService.Current);

        Closed += (_, _) =>
        {
            _testCts?.Cancel();
            _testCts?.Dispose();
        };
    }

    private void InitializeOptions()
    {
        _isLoading = true;

        PresetComboBox.ItemsSource = ProviderPreset.All;
        PresetComboBox.DisplayMemberPath = nameof(ProviderPreset.DisplayName);

        TriggerKeyComboBox.ItemsSource = new[]
        {
            new OptionItem<TriggerKeyOption>(TriggerKeyOption.Alt, "Alt 键（默认 · 左/右 Alt 均可）"),
            new OptionItem<TriggerKeyOption>(TriggerKeyOption.RightAlt, "右 Alt 键（完全不冲突左 Alt 快捷键）"),
            new OptionItem<TriggerKeyOption>(TriggerKeyOption.Ctrl, "Ctrl 键"),
            new OptionItem<TriggerKeyOption>(TriggerKeyOption.Shift, "Shift 键"),
            new OptionItem<TriggerKeyOption>(TriggerKeyOption.MouseXButton1, "鼠标侧键 1（后退键）"),
            new OptionItem<TriggerKeyOption>(TriggerKeyOption.MouseXButton2, "鼠标侧键 2（前进键）")
        };

        AccentComboBox.ItemsSource = new[]
        {
            new OptionItem<AccentOption>(AccentOption.UsEnglish, "美式英语 (US)"),
            new OptionItem<AccentOption>(AccentOption.UkEnglish, "英式英语 (UK)")
        };

        _isLoading = false;
    }

    private void LoadFromSettings(AppSettings s)
    {
        _isLoading = true;

        var preset = ProviderPreset.All.FirstOrDefault(p => p.Id == s.PresetId) ?? ProviderPreset.All[0];
        PresetComboBox.SelectedItem = preset;
        PresetHintText.Text = preset.HintText;

        ApiKeyPasswordBox.Password = s.ApiKey;
        ApiKeyPlainTextBox.Text = s.ApiKey;
        ModelTextBox.Text = s.Model;
        BaseUrlTextBox.Text = s.BaseUrl;
        ProxyTextBox.Text = s.ProxyUrl;

        SelectOption(TriggerKeyComboBox, s.TriggerKey);
        SelectOption(AccentComboBox, s.EnglishAccent);

        AutoSelectCheckBox.IsChecked = s.AutoTranslateOnMouseSelect;
        AutoStartCheckBox.IsChecked = s.AutoStartWithWindows;

        _isLoading = false;
    }

    private static void SelectOption<T>(System.Windows.Controls.ComboBox combo, T value)
    {
        foreach (var item in combo.Items)
        {
            if (item is OptionItem<T> opt && EqualityComparer<T>.Default.Equals(opt.Value, value))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private AppSettings BuildCandidateSettings()
    {
        var preset = PresetComboBox.SelectedItem as ProviderPreset ?? ProviderPreset.All[0];
        var apiKey = (_isKeyVisible ? ApiKeyPlainTextBox.Text : ApiKeyPasswordBox.Password).Trim();
        var triggerKey = (TriggerKeyComboBox.SelectedItem as OptionItem<TriggerKeyOption>)?.Value ?? TriggerKeyOption.Alt;
        var accent = (AccentComboBox.SelectedItem as OptionItem<AccentOption>)?.Value ?? AccentOption.UsEnglish;

        var updated = _settingsService.Current.Clone();
        updated.PresetId = preset.Id;
        updated.ProviderKind = preset.Kind;
        updated.ApiKey = apiKey;
        updated.Model = ModelTextBox.Text.Trim();
        updated.BaseUrl = BaseUrlTextBox.Text.Trim();
        updated.ProxyUrl = ProxyTextBox.Text.Trim();
        updated.TriggerKey = triggerKey;
        updated.EnglishAccent = accent;
        updated.AutoTranslateOnMouseSelect = AutoSelectCheckBox.IsChecked == true;
        updated.AutoStartWithWindows = AutoStartCheckBox.IsChecked == true;
        return updated;
    }

    private void PresetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;
        if (PresetComboBox.SelectedItem is not ProviderPreset preset) return;

        ModelTextBox.Text = preset.DefaultModel;
        BaseUrlTextBox.Text = preset.BaseUrl;
        PresetHintText.Text = preset.HintText;
    }

    private void ToggleKeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isKeyVisible)
        {
            ApiKeyPlainTextBox.Text = ApiKeyPasswordBox.Password;
            ApiKeyPasswordBox.Visibility = Visibility.Collapsed;
            ApiKeyPlainTextBox.Visibility = Visibility.Visible;
            ToggleKeyButton.Content = "隐藏";
            _isKeyVisible = true;
        }
        else
        {
            ApiKeyPasswordBox.Password = ApiKeyPlainTextBox.Text;
            ApiKeyPlainTextBox.Visibility = Visibility.Collapsed;
            ApiKeyPasswordBox.Visibility = Visibility.Visible;
            ToggleKeyButton.Content = "显示";
            _isKeyVisible = false;
        }
    }

    private async void TestConnectionButton_Click(object sender, RoutedEventArgs e)
    {
        var candidate = BuildCandidateSettings();
        if (!candidate.HasApiKey)
        {
            TestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            TestStatusText.Text = "请先填入 API Key。";
            return;
        }

        _testCts?.Cancel();
        _testCts?.Dispose();
        _testCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        TestConnectionButton.IsEnabled = false;
        TestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
        TestStatusText.Text = "正在测试连接...";

        var sw = Stopwatch.StartNew();
        try
        {
            var reply = await _translationService.TestConnectionAsync(candidate, _testCts.Token);
            sw.Stop();
            TestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            TestStatusText.Text = $"✓ 连接成功 ({sw.ElapsedMilliseconds}ms)：Hello → {reply}";
        }
        catch (Exception ex)
        {
            TestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            TestStatusText.Text = $"✗ {ex.Message}";
        }
        finally
        {
            TestConnectionButton.IsEnabled = true;
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var updated = BuildCandidateSettings();
        _settingsService.Save(updated);
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            // Ignore browser launch errors
        }
        e.Handled = true;
    }
}
