using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using WinModes.App.Services;
using WinModes.Core;
using WinModes.Core.Engine;
using WinModes.Core.IO;

namespace WinModes.App.Pages;

/// <summary>Preferences: startup, window behaviour and opt-in automation. Saved on every change.</summary>
public partial class SettingsPage : Page
{
    private static readonly Choice[] ThemeChoices = [new(AppSettings.DarkTheme, Loc.T("Dark")), new(AppSettings.LightTheme, Loc.T("Light"))];
    private static readonly int[] IdleMinutes = [30, 60, 120, 240];
    private static readonly int[] WslLimitsGb = [4, 6, 8, 12, 16];

    private readonly bool _loaded;

    public SettingsPage()
    {
        InitializeComponent();

        var settings = AppSettings.Load();
        StartWithWindows.IsChecked = AppSettings.StartsWithWindows;
        StartMinimized.IsChecked = settings.StartMinimized;
        CloseToTray.IsChecked = settings.CloseToTray;
        ConfirmBeforeActivate.IsChecked = settings.ConfirmBeforeActivate;
        ShowAiMemoryInTray.IsChecked = settings.ShowAiMemoryInTray;
        EnableHotkeys.IsChecked = settings.EnableHotkeys;

        Theme.ItemsSource = ThemeChoices;
        Theme.SelectedItem = ThemeChoices.FirstOrDefault(choice => choice.Mode == settings.Theme) ?? ThemeChoices[0];
        LanguageChoice.ItemsSource = Loc.Languages;
        LanguageChoice.SelectedItem = Loc.Languages.FirstOrDefault(language => language.Code == settings.Language) ?? Loc.Languages[0];
        var idleChoices = new List<Limit> { new(0, Loc.T("Never")) };
        idleChoices.AddRange(IdleMinutes.Select(minutes => new Limit(minutes, minutes < 60 ? Loc.F("After {0} minutes", minutes) : Loc.F("After {0} h", minutes / 60))));
        AutoEndIdle.ItemsSource = idleChoices;
        AutoEndIdle.SelectedItem = idleChoices.FirstOrDefault(choice => choice.Gb == settings.AutoEndIdleMinutes) ?? idleChoices[0];
        JournalRow.Description = Privacy.Path(AppPaths.JournalDirectory);
        PrivacyMode.IsChecked = settings.PrivacyMode;
        var monitoring = settings.Monitoring;
        MonitorCpu.IsChecked = monitoring.Cpu;
        MonitorMemory.IsChecked = monitoring.Memory;
        MonitorNetwork.IsChecked = monitoring.Network;
        MonitorGpuDisk.IsChecked = monitoring.GpuDisk;
        MonitorAiTools.IsChecked = monitoring.AiTools;
        MonitorProcesses.IsChecked = monitoring.Processes;
        PrepareInBackground.IsChecked = monitoring.PrepareInBackground;

        var choices = new List<Choice> { new(null, Loc.T("None")) };
        choices.AddRange(ModeCatalog.Load().Select(entry => new Choice(entry.Profile.Mode, entry.Profile.Label)));
        AutoMode.ItemsSource = choices;
        AutoMode.SelectedItem = choices.FirstOrDefault(choice => choice.Mode == settings.AutoActivateMode) ?? choices[0];

        var currentWsl = File.Exists(WslConfig.DefaultPath) ? WslConfig.ReadMemoryGb(File.ReadAllText(WslConfig.DefaultPath)) : null;
        var wslChoices = new List<Limit> { new(0, Loc.T("No limit set")) };
        wslChoices.AddRange(WslLimitsGb.Union(currentWsl is { } gb ? [gb] : []).Order().Select(value => new Limit(value, $"{value} GB")));
        WslMemory.ItemsSource = wslChoices;
        WslMemory.SelectedItem = wslChoices.FirstOrDefault(choice => choice.Gb == (currentWsl ?? 0)) ?? wslChoices[0];

        // Setting the initial values raises the change events; only user changes are saved.
        _loaded = true;
        if (LanguageChoice.SelectedItem is Language savedLanguage && savedLanguage.Code != Loc.Current)
        {
            LanguageRow.Description = Loc.F("{0} saved. Restart WinModes to use this language.", savedLanguage.Name);
        }
        ShowStartupWarning();
        ShowMonitoringState();
    }

    /// <summary>The options that live on the AI tools cannot be used while their reading is off: they would never see anything.</summary>
    private void ShowMonitoringState()
    {
        MonitoringGate.Apply(MonitorAiTools.IsChecked == true, ShowAiMemoryInTray, AutoEndIdle, TrayMemoryRow, IdleRow);
    }

    private void OnMonitoringChanged(object sender, RoutedEventArgs e)
    {
        Save();
        ShowMonitoringState();
    }

    private void ShowStartupWarning()
    {
        var broken = AppSettings.StartupState == StartupState.TargetMissing;
        StartupWarning.Visibility = broken ? Visibility.Visible : Visibility.Collapsed;
        StartupWarning.Background = Palette.Tint(Palette.Power);
        StartupWarning.BorderBrush = Palette.Power;
        StartupWarningIcon.Foreground = Palette.Power;
    }

    /// <summary>Points the startup entry to the copy of WinModes that is running now.</summary>
    private void OnFixStartup(object sender, RoutedEventArgs e)
    {
        AppSettings.SetStartWithWindows(true, StartMinimized.IsChecked == true);
        ShowStartupWarning();
    }

    private void OnChanged(object sender, RoutedEventArgs e) => Save();

    private void OnAutoModeChanged(object sender, SelectionChangedEventArgs e) => Save();

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || LanguageChoice.SelectedItem is not Language language)
        {
            return;
        }

        try
        {
            // Language is a UI preference; changing it must not update the Windows startup entry.
            (AppSettings.Load() with { Language = language.Code }).SaveUiPreference();
            LanguageRow.Description = Loc.F("{0} saved. Restart WinModes to use this language.", language.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LanguageRow.Description = Loc.F("The language could not be saved: {0}", ex.Message);
        }
    }

    private void Save()
    {
        if (!_loaded)
        {
            return;
        }

        var minimized = StartMinimized.IsChecked == true;
        AppSettings.SetStartWithWindows(StartWithWindows.IsChecked == true, minimized);
        (AppSettings.Load() with
        {
            StartMinimized = minimized,
            CloseToTray = CloseToTray.IsChecked == true,
            ConfirmBeforeActivate = ConfirmBeforeActivate.IsChecked == true,
            ShowAiMemoryInTray = ShowAiMemoryInTray.IsChecked == true,
            EnableHotkeys = EnableHotkeys.IsChecked == true,
            PrivacyMode = PrivacyMode.IsChecked == true,
            Theme = (Theme.SelectedItem as Choice)?.Mode ?? AppSettings.DarkTheme,
            Language = (LanguageChoice.SelectedItem as Language)?.Code ?? Loc.DefaultLanguage,
            AutoEndIdleMinutes = (AutoEndIdle.SelectedItem as Limit)?.Gb ?? 0,
            AutoActivateMode = (AutoMode.SelectedItem as Choice)?.Mode,
            Monitoring = new MonitoringSettings
            {
                Cpu = MonitorCpu.IsChecked == true,
                Memory = MonitorMemory.IsChecked == true,
                Network = MonitorNetwork.IsChecked == true,
                GpuDisk = MonitorGpuDisk.IsChecked == true,
                AiTools = MonitorAiTools.IsChecked == true,
                Processes = MonitorProcesses.IsChecked == true,
                PrepareInBackground = PrepareInBackground.IsChecked == true,
            },
        }).Save();
        Privacy.Set(PrivacyMode.IsChecked == true);
        JournalRow.Description = Privacy.Path(AppPaths.JournalDirectory);
        (Application.Current as App)?.ApplyDisplaySettings();
    }

    private void OnWslMemoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || WslMemory.SelectedItem is not Limit limit)
        {
            return;
        }

        try
        {
            var path = WslConfig.DefaultPath;
            var content = File.Exists(path) ? File.ReadAllText(path) : "";
            var updated = WslConfig.WithMemoryGb(content, limit.Gb == 0 ? null : limit.Gb);
            if (updated == content)
            {
                return;
            }

            // Keep the file as it was before WinModes first touched it.
            var backup = path + ".winmodes.bak";
            if (File.Exists(path) && !File.Exists(backup))
            {
                File.Copy(path, backup);
            }

            AtomicFile.WriteAllText(path, updated);
            WslRow.Description = Loc.T("Saved. It applies the next time WSL starts (after 'wsl --shutdown' or a restart of Docker Desktop).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WslRow.Description = Loc.F("The .wslconfig file could not be written: {0}", ex.Message);
        }
    }

    private void OnOpenJournal(object sender, RoutedEventArgs e)
    {
        // The folder only exists after the first switch.
        var folder = Directory.Exists(AppPaths.JournalDirectory) ? AppPaths.JournalDirectory : AppPaths.DataDirectory;
        if (Directory.Exists(folder))
        {
            using var process = Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { folder } });
        }
        else
        {
            JournalRow.Description = Loc.F("{0} (created at the first mode switch)", Privacy.Path(AppPaths.JournalDirectory));
        }
    }

    private sealed record Choice(string? Mode, string Label);

    private sealed record Limit(int Gb, string Label);
}
