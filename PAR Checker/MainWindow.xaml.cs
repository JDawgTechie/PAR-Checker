using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Microsoft.VisualBasic.FileIO;

namespace ParChecker;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer monitorDelay = new() { Interval = TimeSpan.FromMilliseconds(900) };
    private readonly List<FileSystemWatcher> watchers = [];
    private readonly List<RecoveryGroup> recoveryGroups = [];
    private readonly HashSet<string> expandedRecoveryPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<FileRow> fileRows = [];
    private CancellationTokenSource? operation;
    private ArchiveCheck? check;
    private string? currentArchive;
    private string[]? manuallyLoadedPaths;
    private string? dataFolder;
    private string committedFolderText = string.Empty;
    private bool initialized;
    private bool closeAfterCancel;
    private bool monitorInvalidated;
    private bool updatingRows;
    private string? groupSelectionAnchor;

    public MainWindow()
    {
        InitializeComponent();
        FileGrid.ItemsSource = fileRows;
        WindowChromeService.Attach(this, WindowFrame);
        App.RestorePlacement(this);
        SourceInitialized += (_, _) => ThemeService.ApplyTitleBar(this, App.Settings.Dark);
        DarkSwitch.IsChecked = App.Settings.Dark;
        ThemeName.Text = App.Settings.Dark ? "Dark" : "Light";
        AutoVerifyCheck.IsChecked = App.Settings.AutoVerify;
        MonitorCheck.IsChecked = App.Settings.Monitor;
        AutoRepairCheck.IsChecked = App.Settings.AutoRepair;
        RemoveBackupsCheck.IsChecked = App.Settings.RemoveBackups;
        RemoveRecoveryCheck.IsChecked = App.Settings.RemoveRecoveryVolumes;
        RecycleCheck.IsChecked = App.Settings.Recycle;
        ThreadsSlider.Value = App.Settings.ThreadPercent;
        UpdateThreadSummary();
        dataFolder = App.Settings.DataFolder;
        ShowDataFolderPath(dataFolder);
        initialized = true;
        UpdateButtons();
        monitorDelay.Tick += MonitorTick;
        Loaded += OpenStartupFile;
    }

    private async void OpenStartupFile(object sender, RoutedEventArgs e)
    {
        Loaded -= OpenStartupFile;
        ReadExplorerOptions();
        string[] arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
        if (arguments is [ExplorerSelection.Argument, var selection])
        {
            try { await OpenArchivesAsync(ExplorerSelection.Read(selection)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                StatusText.Text = error.Message;
            }
            return;
        }
        if (arguments is ["--create", var source])
        {
            await CreateAsync(source);
            return;
        }
        string? path = arguments.FirstOrDefault(IsArchive);
        if (path != null)
            await OpenArchiveAsync(path, allowAutomaticRepair: arguments.FirstOrDefault() != "--verify");
        else if (!string.IsNullOrWhiteSpace(dataFolder))
            await ProcessDataFolderAsync();
    }

    private void ToggleSettings(object sender, RoutedEventArgs e)
    {
        bool open = SettingsScroll.Visibility != Visibility.Visible;
        Workspace.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        SettingsScroll.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SettingsGlyph.Text = open ? "\uE72B" : "\uE713";
        string label = open ? "Return" : "Settings";
        SettingsButton.ToolTip = label;
        AutomationProperties.SetName(SettingsButton, label);
        if (open) ReadExplorerOptions();
    }

    private void MinimizeClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void MaximizeClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void CloseClick(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void ThemeClick(object sender, RoutedEventArgs e)
    {
        App.Settings.Dark = DarkSwitch.IsChecked == true;
        ThemeName.Text = App.Settings.Dark ? "Dark" : "Light";
        App.ApplyTheme();
        App.SaveSettings();
    }

    private void ThreadsChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!initialized) return;
        App.Settings.ThreadPercent = WorkBudget.Percent((int)e.NewValue);
        UpdateThreadSummary();
        App.SaveSettings();
    }

    private void UpdateThreadSummary()
    {
        int percent = App.Settings.ThreadPercent;
        ThreadSummary.Text = $"{percent}% · {WorkBudget.Workers(percent)} of {WorkBudget.LogicalProcessors}";
    }

    private void AutomationChanged(object sender, RoutedEventArgs e)
    {
        App.Settings.AutoVerify = AutoVerifyCheck.IsChecked == true;
        App.Settings.Monitor = MonitorCheck.IsChecked == true;
        App.Settings.AutoRepair = AutoRepairCheck.IsChecked == true;
        App.Settings.RemoveBackups = RemoveBackupsCheck.IsChecked == true;
        App.Settings.RemoveRecoveryVolumes = RemoveRecoveryCheck.IsChecked == true;
        App.Settings.Recycle = RecycleCheck.IsChecked == true;
        App.SaveSettings();
        if (operation == null) SetUpMonitor();
    }

    private void ReadExplorerOptions()
    {
        try
        {
            var (state, commands) = ExplorerIntegration.Read();
            ExplorerRegisterButton.IsEnabled = ExplorerMenu.IsEnabled = true;
            ExplorerMenu.IsChecked = state == ExplorerRegistrationState.Unregistered ? App.Settings.ExplorerCommands == true : commands;
            ExplorerRegisterButton.Content = state switch
            {
                ExplorerRegistrationState.Current => "Unregister",
                ExplorerRegistrationState.NeedsUpdate => "Re-Register",
                _ => "Register"
            };
            ExplorerStatus.Text = state switch
            {
                ExplorerRegistrationState.Current => "Registered for this copy of PAR Checker",
                ExplorerRegistrationState.NeedsUpdate => "Registration needs updating for this copy of PAR Checker",
                _ when ExplorerMenu.IsChecked == true => "For this change to take effect, Explorer integration must be registered.",
                _ => "PAR Checker is not registered"
            };
        }
        catch (Exception error) when (IsExplorerRegistrationError(error))
        {
            ExplorerRegisterButton.IsEnabled = ExplorerMenu.IsEnabled = false;
            ExplorerStatus.Text = error.Message;
        }
    }

    private void ExplorerRegisterClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var (state, _) = ExplorerIntegration.Read();
            bool commands = ExplorerMenu.IsChecked == true;
            if (state == ExplorerRegistrationState.Current) ExplorerIntegration.Unregister();
            else ExplorerIntegration.Register(commands);
            App.Settings.ExplorerCommands = commands;
            App.SaveSettings();
            ReadExplorerOptions();
        }
        catch (Exception error) when (IsExplorerRegistrationError(error))
        {
            ReadExplorerOptions();
            ExplorerStatus.Text = error.Message;
        }
    }

    private void ExplorerCommandsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            bool enabled = ExplorerMenu.IsChecked == true;
            bool applied = ExplorerIntegration.SetCreateCommands(enabled);
            App.Settings.ExplorerCommands = enabled;
            App.SaveSettings();
            ReadExplorerOptions();
            if (!applied && enabled) ExplorerStatus.Text = "For this change to take effect, Explorer integration must be registered.";
        }
        catch (Exception error) when (IsExplorerRegistrationError(error))
        {
            ReadExplorerOptions();
            ExplorerStatus.Text = error.Message;
        }
    }

    private static bool IsExplorerRegistrationError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException;

    private void LicensesClick(object sender, RoutedEventArgs e) =>
        new LicenseDialog { Owner = this }.ShowDialog();

    private void CanOpen(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = initialized && operation == null && Workspace.Visibility == Visibility.Visible;

    private async void OpenClick(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Filter = "Recovery files (*.par2;*.par;*.p??)|*.par2;*.par;*.p??",
            CheckFileExists = true,
            Multiselect = true,
            InitialDirectory = dataFolder ?? string.Empty
        };
        if (picker.ShowDialog(this) == true) await OpenArchivesAsync(picker.FileNames);
    }

    private async void VerifyClick(object sender, RoutedEventArgs e)
    {
        if (operation != null || !CommitDataFolder()) return;
        if (FileGrid.SelectedItem is FileRow && currentArchive != null)
            await VerifyAsync(currentArchive);
        else if (manuallyLoadedPaths is [var path])
            await VerifyAsync(path);
        else if (manuallyLoadedPaths is { } paths)
            await ProcessRecoverySetsAsync(() => paths, verify: true, manuallyLoaded: paths);
        else if (dataFolder != null)
            await ProcessDataFolderAsync(verifyRequested: true);
        else if (currentArchive != null)
            await VerifyAsync(currentArchive);
        else
            StatusText.Text = "Open a recovery file or choose a data folder.";
    }

    private async void RepairClick(object sender, RoutedEventArgs e)
    {
        if (!CommitDataFolder()) return;
        var targets = RepairTargets().ToArray();
        if (targets.Length == 0) return;
        var cleanup = CleanupOptions.Read();
        if (targets is [var target])
        {
            if (!string.Equals(target.Group.Path, currentArchive, StringComparison.OrdinalIgnoreCase))
                SelectRecoveryGroup(target.Group);
            bool recheck = recoveryGroups.Count > 1;
            await RunAsync(target.Group.Path, (workers, progress, token) =>
                recheck ? RepairTarget(target.Result, cleanup, workers, progress, token)
                    : Repair(target.Result, cleanup, workers, progress, token), "Repairing");
            return;
        }

        StopMonitor();
        await RunOperationAsync("Repairing recovery sets", (workers, progress, token) =>
        {
            int complete = 0;
            for (int index = 0; index < targets.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var item = targets[index];
                string path = item.Group.Path;
                var groupProgress = new RecoveryGroupProgress(item.Group, index, targets.Length, progress);
                groupProgress.Report(new ArchiveProgress("Preparing repair", 0));
                RecoveryGroup updated;
                try
                {
                    ArchiveCheck result = RepairTarget(item.Result, cleanup, workers, groupProgress, token);
                    updated = new RecoveryGroup(path, result, result.Status ?? Summary(result));
                    if (result.Complete) complete++;
                }
                catch (Exception error) when (IsArchiveError(error))
                {
                    updated = new RecoveryGroup(path, null, error.GetBaseException().Message);
                }
                FinishGroup(item.Group, updated, index + 1, targets.Length);
            }
            return complete;
        }, complete => StatusText.Text = $"{complete:N0} of {targets.Length:N0} recovery sets complete.");
    }

    private IEnumerable<(RecoveryGroup Group, ArchiveCheck Result)> RepairTargets()
    {
        var selectedGroups = FileGrid.SelectedItems.Cast<FileRow>().Select(row => row.Group).ToHashSet();
        foreach (RecoveryGroup group in recoveryGroups)
        {
            if (selectedGroups.Count > 0 && !selectedGroups.Contains(group)) continue;
            var result = string.Equals(group.Path, currentArchive, StringComparison.OrdinalIgnoreCase) ? check : group.Result;
            if (result is { CanRepair: true }) yield return (group, result);
        }
    }

    private static ArchiveCheck RepairTarget(ArchiveCheck previous, CleanupOptions cleanup, int workers,
        IProgress<ArchiveProgress> progress, CancellationToken token)
    {
        ArchiveCheck verified = CheckArchive(previous.Archive.IndexPath, workers,
            new ArchiveProgressRange(progress, 0, 0.35), token, previous.Archive.DataFolder);
        return verified.CanRepair
            ? Repair(verified, cleanup, workers, new ArchiveProgressRange(progress, 0.35, 1), token)
            : verified;
    }

    private void FolderClick(object sender, RoutedEventArgs e)
    {
        if (!CommitDataFolder() || EffectiveDataFolder is not { } folder) return;
        try { Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            StatusText.Text = error.Message;
        }
    }

    private async void DataFolderClick(object sender, RoutedEventArgs e)
    {
        if (operation != null) return;
        var picker = new OpenFolderDialog
        {
            Title = "Select the Folder Containing the Protected Files",
            InitialDirectory = EffectiveDataFolder ?? string.Empty
        };
        if (picker.ShowDialog(this) != true) return;
        DataFolderPath.Text = picker.FolderName;
        await ProcessDataFolderAsync();
    }

    private string? EffectiveDataFolder => dataFolder ?? (currentArchive == null ? null : Path.GetDirectoryName(currentArchive));

    private bool FolderEditPending => DataFolderPath.Text != committedFolderText;

    private void DataFolderTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!initialized) return;
        DataFolderError.Visibility = Visibility.Collapsed;
        if (FolderEditPending) StopMonitor();
        UpdateButtons();
    }

    private void DataFolderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (DataFolderPath.IsKeyboardFocusWithin || !DataFolderPath.Focus()) return;
        e.Handled = true;
    }

    private void DataFolderGotFocus(object sender, KeyboardFocusChangedEventArgs e) => DataFolderPath.SelectAll();

    private async void DataFolderKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await ProcessDataFolderAsync();
    }

    private async void DataFolderPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (!e.SourceDataObject.GetDataPresent(DataFormats.UnicodeText)) return;
        await Dispatcher.Yield(DispatcherPriority.Background);
        if (!e.CommandCancelled) await ProcessDataFolderAsync();
    }

    private void DataFolderLostFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitDataFolder();

    private bool CommitDataFolder()
    {
        if (!initialized || operation != null) return true;
        if (!FolderEditPending)
        {
            SetUpMonitor();
            return true;
        }

        string path = DataFolderPath.Text.Trim();
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path[1..^1].Trim();
        if (path.Length > 0 && (!Path.IsPathFullyQualified(path) || !Directory.Exists(path)))
        {
            DataFolderError.Visibility = Visibility.Visible;
            return false;
        }

        string? previousFolder = EffectiveDataFolder;
        SaveDataFolder(path.Length == 0 ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        if (!string.Equals(previousFolder, EffectiveDataFolder, StringComparison.OrdinalIgnoreCase))
        {
            if (dataFolder != null)
            {
                ClearRecoveryGroups();
                StatusText.Text = "Click Verify to scan this folder.";
            }
            else
            {
                check = null;
                StatusText.Text = "Data folder cleared. Click Verify to recheck the current set.";
            }
        }
        UpdateButtons();
        SetUpMonitor();
        return true;
    }

    private void SaveDataFolder(string? folder)
    {
        dataFolder = folder;
        if (App.Settings.DataFolder != folder)
        {
            App.Settings.DataFolder = folder;
            App.SaveSettings();
        }
        ShowDataFolderPath(folder);
    }

    private void ShowDataFolderPath(string? folder)
    {
        committedFolderText = folder ?? string.Empty;
        DataFolderPath.Text = committedFolderText;
    }

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        operation?.Cancel();
        CancelButton.IsEnabled = false;
        StatusText.Text = "Canceling…";
    }

    private async void CreateClick(object sender, RoutedEventArgs e) => await CreateAsync();

    private async Task CreateAsync(string? source = null)
    {
        string[] files;
        if (source != null && File.Exists(source))
            files = [source];
        else
        {
            var picker = new OpenFileDialog
            {
                Title = "Select Files to Protect",
                Filter = "All files (*.*)|*.*",
                Multiselect = true,
                InitialDirectory = source != null && Directory.Exists(source) ? source : dataFolder ?? string.Empty
            };
            if (picker.ShowDialog(this) != true) return;
            files = picker.FileNames;
        }
        var target = new SaveFileDialog
        {
            Title = "Save Recovery Set",
            Filter = "PAR2 recovery set (*.par2)|*.par2",
            DefaultExt = ".par2",
            InitialDirectory = Path.GetDirectoryName(files[0]),
            FileName = Path.GetFileNameWithoutExtension(files[0]) + ".par2",
            OverwritePrompt = false
        };
        if (target.ShowDialog(this) != true || !ReadCreationOptions(out int redundancy, out int blockSize)) return;
        bool verifyCreatedSet = App.Settings.AutoVerify;
        ClearRecoveryGroups();
        await RunAsync(target.FileName, (workers, progress, token) =>
        {
            ArchiveCreator.Create(target.FileName, files, redundancy, blockSize, workers,
                verifyCreatedSet ? new ArchiveProgressRange(progress, 0, 0.85) : progress, token);
            return verifyCreatedSet ? CheckArchive(target.FileName, workers, new ArchiveProgressRange(progress, 0.85, 1), token) : null;
        }, "Creating recovery set", verifyCreatedSet ? "Recovery set created and verified." : "Recovery set created. Ready to verify.",
            createdInArchiveFolder: true);
    }

    private bool ReadCreationOptions(out int redundancy, out int blockSize)
    {
        var panel = new StackPanel { Margin = new Thickness(18) };
        var redundancyLabel = new TextBlock { Text = "Recovery Data · 10%" };
        var redundancySlider = new Slider
        {
            Minimum = 1, Maximum = 30, Value = 10, IsSnapToTickEnabled = true, TickFrequency = 1,
            Style = (Style)FindResource("SettingsSlider"), Margin = new Thickness(0, 6, 0, 16)
        };
        AutomationProperties.SetName(redundancySlider, "Recovery data percentage");
        redundancySlider.ValueChanged += (_, e) => redundancyLabel.Text = $"Recovery Data · {e.NewValue:0}%";
        panel.Children.Add(redundancyLabel);
        var customBlock = new TextBox { Margin = new Thickness(0, 6, 0, 0) };
        var blockLabel = new Label { Content = "Block Size in KiB (blank for automatic)", Target = customBlock, Padding = new Thickness(0) };
        blockLabel.SetResourceReference(ForegroundProperty, "InkBrush");
        panel.Children.Add(redundancySlider);
        panel.Children.Add(blockLabel);
        panel.Children.Add(customBlock);
        var error = new TextBlock { Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        error.SetResourceReference(ForegroundProperty, "DangerTextBrush");
        panel.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var create = new Button { Content = "Create", IsDefault = true, Style = (Style)FindResource("Primary") };
        buttons.Children.Add(cancel);
        buttons.Children.Add(create);
        panel.Children.Add(buttons);
        var dialog = new Window
        {
            Owner = this, Title = "Create Recovery Set", Content = panel, Width = 450, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Style = (Style)FindResource("AppWindowStyle"), ShowInTaskbar = false
        };
        dialog.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        dialog.SourceInitialized += (_, _) => ThemeService.ApplyTitleBar(dialog, App.Settings.Dark);
        int parsedSize = 0;
        create.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(customBlock.Text) &&
                (!int.TryParse(customBlock.Text, NumberStyles.None, CultureInfo.InvariantCulture, out parsedSize) ||
                    parsedSize is < 1 or > 262144))
            {
                error.Text = "Enter a block size from 1 to 262,144 KiB, or leave it blank.";
                customBlock.Focus();
                return;
            }
            dialog.DialogResult = true;
        };
        bool accepted = dialog.ShowDialog() == true;
        redundancy = (int)redundancySlider.Value;
        blockSize = parsedSize * 1024;
        return accepted;
    }

    private static bool IsArchive(string path) =>
        Path.GetExtension(path).Equals(".par2", StringComparison.OrdinalIgnoreCase) || Par1Archive.IsPath(path);

    private void FileDragOver(object sender, DragEventArgs e)
    {
        bool accept = operation == null && Workspace.Visibility == Visibility.Visible &&
            e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] paths &&
            paths.Any(IsArchive);
        e.Effects = accept ? DragDropEffects.Copy : DragDropEffects.None;
        DropOutline.Visibility = accept ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private void FileDragLeave(object sender, DragEventArgs e)
    {
        if (!new Rect(WindowFrame.RenderSize).Contains(e.GetPosition(WindowFrame))) DropOutline.Visibility = Visibility.Collapsed;
    }

    private async void FileDrop(object sender, DragEventArgs e)
    {
        DropOutline.Visibility = Visibility.Collapsed;
        if (operation != null || Workspace.Visibility != Visibility.Visible ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        e.Handled = true;
        await OpenArchivesAsync(paths);
    }

    private async Task OpenArchivesAsync(IEnumerable<string> paths)
    {
        string[] recoveryFiles = paths.Where(IsArchive).Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (recoveryFiles.Length == 0)
        {
            StatusText.Text = "No PAR recovery files were selected.";
            return;
        }
        if (recoveryFiles.Length == 1)
            await OpenArchiveAsync(recoveryFiles[0]);
        else
            await ProcessRecoverySetsAsync(() => recoveryFiles, App.Settings.AutoVerify,
                App.Settings.AutoVerify ? null : recoveryFiles);
    }

    private Task OpenArchiveAsync(string path, bool allowAutomaticRepair = true)
    {
        if (operation != null) return Task.CompletedTask;
        path = Path.GetFullPath(path);
        ClearRecoveryGroups();
        SaveDataFolder(Path.GetDirectoryName(path));
        if (!App.Settings.AutoVerify)
        {
            manuallyLoadedPaths = [path];
            var group = new RecoveryGroup(path, null, "Ready to verify");
            UpdateRecoveryGroup(group);
            SelectRecoveryGroup(group);
            OperationProgress.Value = 0;
            return Task.CompletedTask;
        }
        return VerifyAsync(path, allowAutomaticRepair);
    }

    private async Task ProcessDataFolderAsync(bool verifyRequested = false)
    {
        if (operation != null || !CommitDataFolder()) return;
        if (dataFolder is not { } folder) return;

        await ProcessRecoverySetsAsync(() => Directory.EnumerateFiles(folder).Where(IsArchive),
            verifyRequested || App.Settings.AutoVerify);
    }

    private async Task ProcessRecoverySetsAsync(Func<IEnumerable<string>> findFiles, bool verify, string[]? manuallyLoaded = null)
    {
        bool automaticRepair = App.Settings.AutoRepair;
        var cleanup = CleanupOptions.Read();
        ClearRecoveryGroups();
        manuallyLoadedPaths = manuallyLoaded;
        await RunOperationAsync("Looking for recovery sets", (workers, progress, token) =>
        {
            var paths = findFiles().OrderBy(IsRecoveryVolume).ThenBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var groups = new List<RecoveryGroup>();
            var pending = new List<RecoveryGroup>();
            foreach (string path in paths)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    bool par1 = Par1Archive.IsPath(path);
                    string id = par1 ? Par1Archive.ReadSet(path, token) : RecoveryArchive.ReadSet(path, token);
                    string folder = Path.GetDirectoryName(path)!;
                    if (!seen.Add($"{par1}|{id}|{folder}")) continue;
                    var group = new RecoveryGroup(path, null, verify ? "Queued" : "Ready to verify");
                    groups.Add(group);
                    pending.Add(group);
                }
                catch (Exception error) when (IsArchiveError(error))
                {
                    groups.Add(new RecoveryGroup(path, null, error.GetBaseException().Message));
                }
            }
            if (groups.Count == 0) return 0;
            Dispatcher.Invoke(() =>
            {
                recoveryGroups.AddRange(groups);
                SaveDataFolder(Path.GetDirectoryName(groups[0].Path));
                ShowRecoveryRows();
            }, DispatcherPriority.Normal);
            if (!verify) return groups.Count;
            for (int index = 0; index < pending.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                RecoveryGroup group = pending[index];
                var groupProgress = new RecoveryGroupProgress(group, index, pending.Count, progress);
                RecoveryGroup updated;
                try
                {
                    ArchiveCheck result = VerifyAndRepair(group.Path, Path.GetDirectoryName(group.Path), automaticRepair,
                        cleanup, workers, groupProgress, token);
                    updated = new RecoveryGroup(group.Path, result, result.Status ?? Summary(result));
                }
                catch (Exception error) when (IsArchiveError(error))
                {
                    updated = new RecoveryGroup(group.Path, null, error.GetBaseException().Message);
                }
                FinishGroup(group, updated, index + 1, pending.Count);
            }
            return groups.Count;
        }, count =>
        {
            if (count == 0)
            {
                StatusText.Text = "No recovery sets found in this folder.";
                return;
            }
            SelectRecoveryGroup(recoveryGroups[0]);
            if (!verify && count > 1) StatusText.Text = $"Found {count:N0} recovery sets. Click Verify to check them.";
            else if (count > 1) StatusText.Text = $"Checked {count:N0} recovery sets.";
        });
        if (!verify && !closeAfterCancel) OperationProgress.Value = 0;
    }

    private static bool IsRecoveryVolume(string path) =>
        Path.GetFileName(path).Contains(".vol", StringComparison.OrdinalIgnoreCase) ||
        Par1Archive.IsPath(path) && !Path.GetExtension(path).Equals(".par", StringComparison.OrdinalIgnoreCase);

    private void ClearRecoveryGroups()
    {
        StopMonitor();
        manuallyLoadedPaths = null;
        currentArchive = null;
        check = null;
        ArchiveName.Text = "Recovery Set";
        ArchiveName.ToolTip = null;
        groupSelectionAnchor = null;
        recoveryGroups.Clear();
        fileRows.Clear();
        EmptyHint.Visibility = Visibility.Visible;
    }

    private void RecoveryRowChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingRows) return;
        FileRow? preferred = e.AddedItems.OfType<FileRow>().LastOrDefault();
        if (FileGrid.SelectedItems.Count > 1 && FileGrid.SelectedItems.Cast<FileRow>().Any(row => !row.IsHeader))
        {
            preferred ??= FileGrid.SelectedItems.Cast<FileRow>().First();
            updatingRows = true;
            try
            {
                FileGrid.UnselectAll();
                FileGrid.SelectedItems.Add(preferred);
            }
            finally { updatingRows = false; }
        }
        ApplyRecoverySelection(preferred);
    }

    private void ApplyRecoverySelection(FileRow? preferred)
    {
        var row = preferred != null && FileGrid.SelectedItems.Contains(preferred) ? preferred : FileGrid.SelectedItem as FileRow;
        if (row != null &&
            !string.Equals(row.Group.Path, currentArchive, StringComparison.OrdinalIgnoreCase))
            SelectRecoveryGroup(row.Group);
        else
            UpdateButtons();
    }

    private void FileGridMouseDown(object sender, MouseButtonEventArgs e)
    {
        for (Visual? visual = e.OriginalSource as Visual; visual != null; visual = VisualTreeHelper.GetParent(visual) as Visual)
        {
            if (visual is ButtonBase || visual == FileGrid) return;
            if (visual is not DataGridRow { Item: FileRow row } gridRow) continue;

            ModifierKeys modifiers = Keyboard.Modifiers;
            bool extend = modifiers.HasFlag(ModifierKeys.Shift);
            bool toggle = modifiers.HasFlag(ModifierKeys.Control);
            if (!extend && !toggle && gridRow.IsSelected && FileGrid.SelectedItems.Count == 1)
            {
                FileGrid.UnselectAll();
                groupSelectionAnchor = null;
                e.Handled = true;
                return;
            }
            if (!extend && !toggle)
            {
                groupSelectionAnchor = row.IsHeader ? row.Group.Path : null;
                return;
            }

            SelectModifiedRow(row, extend, toggle);
            e.Handled = true;
            return;
        }
    }

    private void SelectModifiedRow(FileRow row, bool extend, bool toggle)
    {
        updatingRows = true;
        try
        {
            if (!row.IsHeader)
            {
                FileGrid.UnselectAll();
                FileGrid.SelectedItems.Add(row);
                groupSelectionAnchor = null;
            }
            else if (extend)
            {
                var headers = fileRows.Where(item => item.IsHeader).ToArray();
                string? anchor = groupSelectionAnchor ?? (FileGrid.SelectedItem as FileRow)?.Group.Path;
                int start = Array.FindIndex(headers, item => string.Equals(item.Group.Path, anchor,
                    StringComparison.OrdinalIgnoreCase));
                int end = Array.IndexOf(headers, row);
                if (start < 0)
                    start = end;
                groupSelectionAnchor = headers[start].Group.Path;
                if (!toggle || FileGrid.SelectedItems.Cast<FileRow>().Any(item => !item.IsHeader)) FileGrid.UnselectAll();
                for (int index = Math.Min(start, end); index <= Math.Max(start, end); index++)
                    if (!FileGrid.SelectedItems.Contains(headers[index])) FileGrid.SelectedItems.Add(headers[index]);
            }
            else
            {
                if (FileGrid.SelectedItem is FileRow { IsHeader: false }) FileGrid.UnselectAll();
                if (FileGrid.SelectedItems.Contains(row)) FileGrid.SelectedItems.Remove(row);
                else FileGrid.SelectedItems.Add(row);
                groupSelectionAnchor = row.Group.Path;
            }
        }
        finally { updatingRows = false; }
        ApplyRecoverySelection(row);
    }

    private void SelectRecoveryGroup(RecoveryGroup group)
    {
        StopMonitor();
        string? groupFolder = group.Result?.Archive.DataFolder ?? Path.GetDirectoryName(group.Path);
        if (!string.Equals(groupFolder, EffectiveDataFolder, StringComparison.OrdinalIgnoreCase))
            SaveDataFolder(groupFolder);
        SetCurrentArchive(group.Path);
        check = group.Result;
        StatusText.Text = group.Status;
        UpdateButtons();
        if (operation == null) SetUpMonitor();
    }

    private void ToggleRecoveryGroup(object sender, RoutedEventArgs e)
    {
        if (operation != null || sender is not Button { DataContext: FileRow header }) return;
        RecoveryGroup group = header.Group;
        bool expanded = !group.Expanded;
        if (expanded) expandedRecoveryPaths.Add(group.Path);
        else expandedRecoveryPaths.Remove(group.Path);
        group.SetExpanded(expanded);
        int index = fileRows.IndexOf(header) + 1;
        if (group.Expanded)
        {
            foreach (FileRow row in ProtectedFileRows(group)) fileRows.Insert(index++, row);
        }
        else
        {
            if (FileGrid.SelectedItem is FileRow selected && selected.Group == group && !selected.IsHeader)
                FileGrid.SelectedItem = header;
            while (index < fileRows.Count && fileRows[index].Group == group) fileRows.RemoveAt(index);
        }
    }

    private sealed record OperationUpdate(RecoveryGroup Group, string Stage, double Fraction, double OverallFraction);

    private sealed class RecoveryGroupProgress(RecoveryGroup group, int index, int total,
        IProgress<OperationUpdate> progress) : IProgress<ArchiveProgress>
    {
        public void Report(ArchiveProgress value)
        {
            double fraction = Math.Clamp(value.Fraction, 0, 0.99);
            progress.Report(new OperationUpdate(group, value.Stage, fraction, (index + fraction) / total));
        }
    }

    private void FinishGroup(RecoveryGroup group, RecoveryGroup updated, int finished, int total)
    {
        Dispatcher.Invoke(() =>
        {
            group.SetProgress(1);
            OperationProgress.IsIndeterminate = false;
            OperationProgress.Value = 100d * finished / total;
            UpdateRecoveryGroup(updated);
        }, DispatcherPriority.Normal);
    }

    private Task VerifyAsync(string path, bool allowAutomaticRepair = true)
    {
        if (!CommitDataFolder()) return Task.CompletedTask;
        bool automaticRepair = allowAutomaticRepair && App.Settings.AutoRepair;
        var cleanup = CleanupOptions.Read();
        string? requestedFolder = dataFolder;
        return RunAsync(path, (workers, progress, token) =>
            VerifyAndRepair(path, requestedFolder, automaticRepair, cleanup, workers, progress, token), "Reading recovery packets");
    }

    private static ArchiveCheck VerifyAndRepair(string path, string? folder, bool automaticRepair, CleanupOptions cleanup,
        int workers, IProgress<ArchiveProgress> progress, CancellationToken token)
    {
        IProgress<ArchiveProgress> verificationProgress = automaticRepair ? new ArchiveProgressRange(progress, 0, 0.35) : progress;
        ArchiveCheck verified = CheckArchive(path, workers, verificationProgress, token, folder);
        return automaticRepair && verified.CanRepair
            ? Repair(verified, cleanup, workers, new ArchiveProgressRange(progress, 0.35, 1), token)
            : verified;
    }

    private static ArchiveCheck CheckArchive(string path, int workers, IProgress<ArchiveProgress> progress, CancellationToken token,
        string? sourceFolder = null)
    {
        progress.Report(new ArchiveProgress("Reading recovery packets", -1));
        var archive = RecoveryArchive.Open(path, workers, token, sourceFolder);
        return ArchiveVerifier.Verify(archive, workers, progress, token);
    }

    private static ArchiveCheck Repair(ArchiveCheck verified, CleanupOptions cleanup, int workers, IProgress<ArchiveProgress> progress, CancellationToken token)
    {
        progress.Report(new ArchiveProgress("Preparing repair", -1));
        string[] backups = ArchiveRepairer.Repair(verified, workers, progress, token);
        var result = new ArchiveCheck(verified.Archive, verified.Files.Select(file => !file.File.Recoverable || file.Complete
            ? file : new FileCheck(file.File, file.File.Path, Enumerable.Repeat(true, file.Valid.Length).ToArray(), true)).ToArray());
        IEnumerable<string> remove = cleanup.RemoveBackups ? backups : [];
        if (cleanup.RemoveRecoveryVolumes && result.Complete) remove = remove.Concat(verified.Archive.VolumePaths);
        int failed = 0;
        foreach (string file in remove)
        {
            try
            {
                if (cleanup.Recycle)
                    FileSystem.DeleteFile(file, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                else File.Delete(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException) { failed++; }
        }
        return result with
        {
            Status = failed > 0 ? $"Repair complete · {failed:N0} files could not be cleaned up" : "Repair complete · Integrity checked"
        };
    }

    private async Task RunAsync(string path, Func<int, IProgress<ArchiveProgress>, CancellationToken, ArchiveCheck?> action,
        string initialStatus, string? success = null, bool createdInArchiveFolder = false)
    {
        if (operation != null) return;
        SetCurrentArchive(path);
        RecoveryGroup? group = recoveryGroups.Find(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
        if (group == null)
        {
            group = new RecoveryGroup(path, null, initialStatus);
            recoveryGroups.Add(group);
            ShowRecoveryRows();
        }
        RecoveryGroup activeGroup = group;
        await RunOperationAsync(initialStatus, (workers, progress, token) =>
        {
            var groupProgress = new RecoveryGroupProgress(activeGroup, 0, 1, progress);
            groupProgress.Report(new ArchiveProgress(initialStatus, 0));
            return action(workers, groupProgress, token);
        }, result =>
        {
            activeGroup.SetProgress(1);
            if (createdInArchiveFolder) SaveDataFolder(Path.GetDirectoryName(path));
            string status = success ?? (result == null ? "Ready to verify" : result.Status ?? Summary(result));
            UpdateRecoveryGroup(new RecoveryGroup(path, result, status));
            StatusText.Text = status;
        });
    }

    private void UpdateRecoveryGroup(RecoveryGroup updatedGroup)
    {
        if (string.Equals(updatedGroup.Path, currentArchive, StringComparison.OrdinalIgnoreCase))
            check = updatedGroup.Result;
        int index = recoveryGroups.FindIndex(group => string.Equals(group.Path, updatedGroup.Path, StringComparison.OrdinalIgnoreCase));
        var rows = RowsForGroup(updatedGroup).ToArray();
        if (index < 0)
        {
            recoveryGroups.Add(updatedGroup);
            foreach (FileRow row in rows) fileRows.Add(row);
        }
        else
        {
            RecoveryGroup previous = recoveryGroups[index];
            recoveryGroups[index] = updatedGroup;
            int first = 0;
            while (fileRows[first].Group != previous) first++;
            FileRow? selected = FileGrid.SelectedItems.Cast<FileRow>().FirstOrDefault(row => row.Group == previous);
            updatingRows = true;
            try
            {
                fileRows[first] = rows[0];
                while (first + 1 < fileRows.Count && fileRows[first + 1].Group == previous)
                    fileRows.RemoveAt(first + 1);
                for (int offset = 1; offset < rows.Length; offset++) fileRows.Insert(first + offset, rows[offset]);
                if (selected != null)
                    FileGrid.SelectedItems.Add(rows.FirstOrDefault(row => row.IsHeader == selected.IsHeader && row.Name == selected.Name) ?? rows[0]);
            }
            finally { updatingRows = false; }
        }
        EmptyHint.Visibility = Visibility.Collapsed;
    }

    private void SetCurrentArchive(string path)
    {
        bool sameArchive = string.Equals(currentArchive, path, StringComparison.OrdinalIgnoreCase);
        if (!sameArchive)
        {
            StopMonitor();
            check = null;
        }
        currentArchive = path;
        ArchiveName.Text = Path.GetFileName(path);
        ArchiveName.ToolTip = path;
    }

    private async Task RunOperationAsync<T>(string initialStatus, Func<int, IProgress<OperationUpdate>, CancellationToken, T> action,
        Action<T> completed)
    {
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        StatusText.Text = initialStatus + "…";
        OperationProgress.Value = 0;
        OperationProgress.IsIndeterminate = true;
        UpdateButtons();
        RecoveryGroup? activeGroup = null;
        var progress = new Progress<OperationUpdate>(update =>
        {
            if (operation != cancellation || cancellation.IsCancellationRequested || !recoveryGroups.Contains(update.Group)) return;
            if (activeGroup != update.Group)
            {
                activeGroup?.SetProgress(null);
                activeGroup = update.Group;
            }
            StatusText.Text = $"{Path.GetFileName(update.Group.Path)} · {update.Stage}…";
            activeGroup.SetProgress(Math.Max(activeGroup.ProgressFraction ?? 0, update.Fraction));
            OperationProgress.IsIndeterminate = false;
            OperationProgress.Value = Math.Max(OperationProgress.Value, update.OverallFraction * 100);
        });
        int workers = WorkBudget.Workers(App.Settings.ThreadPercent);
        try
        {
            T result = await Task.Run(() => action(workers, progress, cancellation.Token));
            completed(result);
            OperationProgress.Value = 100;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            for (int index = 0; index < recoveryGroups.Count; index++)
            {
                RecoveryGroup group = recoveryGroups[index];
                if (group.Result == null && (group == activeGroup || group.Status == "Queued"))
                    recoveryGroups[index] = new RecoveryGroup(group.Path, null, "Canceled");
            }
            if (recoveryGroups.Count > 0) ShowRecoveryRows();
            check = null;
            StatusText.Text = "Canceled. Verify the set to refresh its status.";
            OperationProgress.Value = 0;
        }
        catch (Exception error) when (IsArchiveError(error))
        {
            if (activeGroup != null)
                UpdateRecoveryGroup(new RecoveryGroup(activeGroup.Path, null, error.GetBaseException().Message));
            check = null;
            StatusText.Text = error.GetBaseException().Message;
            OperationProgress.Value = 0;
        }
        finally
        {
            activeGroup?.SetProgress(null);
            operation = null;
            OperationProgress.IsIndeterminate = false;
            UpdateButtons();
            if (closeAfterCancel) Close();
            else SetUpMonitor();
        }
    }

    private static bool IsArchiveError(Exception error) =>
        error.GetBaseException() is IOException or InvalidDataException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or System.Security.Cryptography.CryptographicException;

    private static string Summary(ArchiveCheck result)
    {
        string blocks = $"{result.Archive.Recovery.Length:N0} recovery blocks";
        if (result.Complete) return $"Repair not needed · {blocks}";
        if (result.CanRepair) return $"Repair possible · {result.MissingBlocks:N0} blocks to recover · {blocks}";
        if (result.MissingBlocks > result.Archive.Recovery.Length)
            return $"More recovery blocks needed · {result.MissingBlocks:N0} required · {blocks}";
        return "The damaged files are present in the set for verification only.";
    }

    private void ShowRecoveryRows()
    {
        var savedSelection = FileGrid.SelectedItems.Cast<FileRow>().ToDictionary(row => row.Group.Path,
            row => row.IsHeader ? null : row.Name, StringComparer.OrdinalIgnoreCase);
        updatingRows = true;
        try
        {
            fileRows.Clear();
            foreach (RecoveryGroup group in recoveryGroups)
            {
                bool selectedGroup = savedSelection.TryGetValue(group.Path, out string? selectedFile);
                FileRow? selection = null;
                foreach (FileRow row in RowsForGroup(group))
                {
                    fileRows.Add(row);
                    if (row.IsHeader || row.Name == selectedFile) selection = row;
                }
                if (selectedGroup && selection != null) FileGrid.SelectedItems.Add(selection);
            }
            if (FileGrid.SelectedItem is FileRow selected) FileGrid.ScrollIntoView(selected);
        }
        finally { updatingRows = false; }
        EmptyHint.Visibility = Visibility.Collapsed;
    }

    private IEnumerable<FileRow> RowsForGroup(RecoveryGroup group)
    {
        group.SetExpanded(expandedRecoveryPaths.Contains(group.Path));
        var result = group.Result;
        yield return new FileRow(group, true, Path.GetFileName(group.Path),
            result == null ? "—" : DisplaySize(result.Files.Sum(file => file.File.Length)),
            result == null ? group.Status : GroupStatus(result),
            result?.MissingBlocks.ToString("N0") ?? "—");
        if (!group.Expanded) yield break;
        foreach (FileRow row in ProtectedFileRows(group)) yield return row;
    }

    private static IEnumerable<FileRow> ProtectedFileRows(RecoveryGroup group) =>
        group.Result?.Files.OrderBy(file => file.File.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(file => new FileRow(group, false, file.File.Name, DisplaySize(file.File.Length), Describe(file),
                file.File.Recoverable ? file.Valid.Count(valid => !valid).ToString("N0") : "—")) ?? [];

    private static string GroupStatus(ArchiveCheck result) =>
        result.Complete ? (result.Status == null ? "Verified" : "Repair complete") :
        result.CanRepair ? "Repair possible" :
        result.MissingBlocks > result.Archive.Recovery.Length ? "Needs more blocks" : "Verification only";

    private static string Describe(FileCheck file)
    {
        if (file.Complete) return "Verified";
        if (file.InputPath == null) return "Missing";
        return file.InputPath == file.File.Path ? "Damaged" : "Renamed";
    }

    private static string DisplaySize(long bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824d:0.##} GB",
        >= 1048576 => $"{bytes / 1048576d:0.##} MB",
        >= 1024 => $"{bytes / 1024d:0.##} KB",
        _ => $"{bytes:N0} B"
    };

    private void UpdateButtons()
    {
        bool idle = operation == null;
        CreateButton.IsEnabled = idle;
        DataFolderPath.IsEnabled = idle;
        DataFolderButton.IsEnabled = idle;
        FileGrid.IsEnabled = idle;
        FolderButton.IsEnabled = idle && EffectiveDataFolder != null;
        VerifyButton.IsEnabled = idle;
        int repairCount = idle && !FolderEditPending ? RepairTargets().Count() : 0;
        RepairButton.Content = FileGrid.SelectedItems.Count > 1 || repairCount > 1 ? "Repair All" : "Repair";
        RepairButton.IsEnabled = repairCount > 0;
        RepairButton.Visibility = idle ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.IsEnabled = !idle;
        CommandManager.InvalidateRequerySuggested();
    }

    private void SetUpMonitor()
    {
        if (!App.Settings.AutoVerify || !App.Settings.Monitor || currentArchive == null || FolderEditPending || check?.Complete == true)
        {
            StopMonitor();
            return;
        }
        if (watchers.Count != 0)
        {
            if (monitorInvalidated) monitorDelay.Start();
            return;
        }
        try
        {
            string parityFolder = Path.GetDirectoryName(currentArchive)!;
            string sourceFolder = dataFolder ?? parityFolder;
            foreach (string folder in new[] { parityFolder, sourceFolder }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var watcher = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = folder.Equals(sourceFolder, StringComparison.OrdinalIgnoreCase),
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite
                };
                watchers.Add(watcher);
                watcher.Changed += MonitorChanged;
                watcher.Created += MonitorChanged;
                watcher.Deleted += MonitorChanged;
                watcher.Renamed += MonitorChanged;
                watcher.EnableRaisingEvents = true;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            StopMonitor();
        }
    }

    private void MonitorChanged(object sender, FileSystemEventArgs e)
    {
        if (e.Name?.Contains(".parchecker-tmp", StringComparison.OrdinalIgnoreCase) == true ||
            e.Name?.Contains(".damaged", StringComparison.OrdinalIgnoreCase) == true) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (sender is not FileSystemWatcher watcher || !watchers.Contains(watcher) || !App.Settings.Monitor) return;
            monitorInvalidated = true;
            monitorDelay.Stop();
            monitorDelay.Start();
        });
    }

    private async void MonitorTick(object? sender, EventArgs e)
    {
        monitorDelay.Stop();
        if (operation != null || currentArchive == null || !App.Settings.AutoVerify || !App.Settings.Monitor) return;
        monitorInvalidated = false;
        await VerifyAsync(currentArchive);
    }

    private void StopMonitor()
    {
        monitorDelay.Stop();
        monitorInvalidated = false;
        foreach (var watcher in watchers) watcher.Dispose();
        watchers.Clear();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (operation != null)
        {
            e.Cancel = true;
            closeAfterCancel = true;
            operation.Cancel();
            StatusText.Text = "Canceling…";
        }
        else
        {
            CommitDataFolder();
            StopMonitor();
            App.SavePlacement(this);
        }
        base.OnClosing(e);
    }

    private sealed record FileRow(RecoveryGroup Group, bool IsHeader, string Name, string Size, string Status, string Missing);

    private sealed class RecoveryGroup(string path, ArchiveCheck? result, string status)
        : INotifyPropertyChanged
    {
        public string Path { get; } = path;
        public ArchiveCheck? Result { get; } = result;
        public string Status { get; } = status;
        public double? ProgressFraction { get; private set; }
        public bool IsProcessing => ProgressFraction.HasValue;
        public double ProgressPercent => (ProgressFraction ?? 0) * 100;
        public bool Expanded { get; private set; }
        public bool HasFiles => Result?.Files.Length > 0;
        public string ExpandLabel => Expanded ? "▾" : "▸";
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetProgress(double? fraction)
        {
            if (ProgressFraction == fraction) return;
            bool wasProcessing = IsProcessing;
            ProgressFraction = fraction;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProgressPercent)));
            if (IsProcessing != wasProcessing) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsProcessing)));
        }

        public void SetExpanded(bool expanded)
        {
            if (Expanded == expanded) return;
            Expanded = expanded;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExpandLabel)));
        }
    }

    private sealed record CleanupOptions(bool RemoveBackups, bool RemoveRecoveryVolumes, bool Recycle)
    {
        internal static CleanupOptions Read() => new(App.Settings.RemoveBackups, App.Settings.RemoveRecoveryVolumes, App.Settings.Recycle);
    }
}
