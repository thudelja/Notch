using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using SDBackup.Core;

namespace SDBackup.Windows;

/// <summary>Questions and messages the model needs from the UI.</summary>
public interface IDialogs
{
    bool Confirm(string title, string message, string confirmText);
    void Alert(string title, string message);
    string? PickFolder(string title, string? initialFolder);
}

/// <summary>A confirmed import waiting to copy or copying.</summary>
public sealed record ImportJob(VolumeInfo Volume, ImportPlan Plan, IReadOnlyList<ProjectInfo> Projects, string? PrimaryFolder)
{
    public string Title => Projects.Count switch
    {
        0 => Volume.Name,
        1 => Projects[0].Name,
        _ => Loc.F("{0} + {1} more", Projects[0].Name, Projects.Count - 1),
    };
}

/// <summary>
/// The app's state and the import flow (PORTING.md §4):
/// 1. A card is inserted → it is read in the background (shoot days, cameras, what's new).
/// 2. The user picks a project for each shoot day in the panel.
/// 3. Files are copied into the project folders, verified, and recorded so they aren't offered again.
/// </summary>
public sealed class AppModel : ObservableObject, IDisposable
{
    private const int HistoryLimit = 25;

    private readonly Dispatcher _dispatcher;
    private readonly IDialogs _dialogs;
    private readonly Action<string, string> _notify;
    private readonly string? _historyFile;
    private DriveWatcher? _watcher;

    private List<VolumeInfo> _connected = [];
    private readonly List<VolumeInfo> _analysisQueue = [];
    private VolumeInfo? _analyzing;
    private CancellationTokenSource? _analysisCancel;
    private readonly List<ImportDraftViewModel> _drafts = [];
    private readonly List<ImportJob> _importQueue = [];
    private ImportJob? _activeJob;
    private CancellationTokenSource? _importCancel;
    private string? _importStopReason;
    private CancellationTokenSource? _migrationCancel;
    private string? _migrationStopReason;
    private StatusViewModel? _migrationStatus;
    private readonly List<HistoryEntry> _history;
    private int _selectedYear;
    private bool _yearsFromVideos;

    public AppModel(AppSettings settings, LibraryStore library, BackupLog log, IDialogs dialogs, Action<string, string> notify, string? historyFile)
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        Settings = settings;
        Library = library;
        Log = log;
        _dialogs = dialogs;
        _notify = notify;
        _historyFile = historyFile;
        _history = (historyFile is null ? null : Json.ReadFile<List<HistoryEntry>>(historyFile)) ?? [];

        CancelAnalysisCommand = new RelayCommand(() => _analysisCancel?.Cancel());
        CancelImportCommand = new RelayCommand(CancelImport);
        CancelMigrationCommand = new RelayCommand(CancelMigration);
        OpenProjectsFolderCommand = new RelayCommand(OpenProjectsFolder);
        OpenSettingsCommand = new RelayCommand(() => SettingsRequested?.Invoke());
        OpenLogCommand = new RelayCommand(OpenLog);
        QuitCommand = new RelayCommand(() => Leave(restart: false));
        RestartCommand = new RelayCommand(() => Leave(restart: true));
        ChangeProjectsFolderCommand = new RelayCommand(ChangeProjectsFolder);
        ChangeVideosFolderCommand = new RelayCommand(ChangeVideosFolder);
        KeepVideosWithPhotosCommand = new RelayCommand(() => Settings.VideosFolder = "");
        MoveYearCommand = new RelayCommand(() => MoveYear(SelectedYear), () => CanMoveYear);
        ForgetImportedFilesCommand = new RelayCommand(ForgetImportedFiles);
        ForgetCameraNamesCommand = new RelayCommand(() => Library.ForgetCameraNames());
        ClearHistoryCommand = new RelayCommand(ClearHistory);

        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppSettings.AutoImport)) UpdateIdleStatus();
            if (e.PropertyName is nameof(AppSettings.ProjectsFolder)) RefreshCards();
            if (e.PropertyName is nameof(AppSettings.ProjectsFolder) or nameof(AppSettings.VideosFolder))
            {
                OnPropertyChanged(nameof(ProjectsFolderName));
                RefreshYears();
            }
        };
        RefreshRecent();
        Library.Shoots.Changed += () => _dispatcher.Invoke(RefreshShoots);
        RefreshShoots();
    }

    // ------------------------------------------------------------------ Bindable state

    public AppSettings Settings { get; }
    public LibraryStore Library { get; }
    public BackupLog Log { get; }

    public ObservableCollection<CardViewModel> Cards { get; } = [];
    public ObservableCollection<HistoryItemViewModel> Recent { get; } = [];
    public ObservableCollection<StatusViewModel> Tasks { get; } = [];
    public ObservableCollection<int> Years { get; } = [];

    /// <summary>The first card waiting for a project.</summary>
    public ImportDraftViewModel? CurrentDraft => _drafts.FirstOrDefault();
    public int WaitingCount => _drafts.Count;
    public string MoreWaitingText => _drafts.Count > 1 ? Loc.Plural(_drafts.Count - 1, "+{0} waiting", "+{0} waiting") : "";

    public bool ShowIdle => Tasks.Count == 0 && _drafts.Count == 0;
    public string IdleTitle => Settings.AutoImport ? Loc.T("Ready") : Loc.T("Auto Import is off");
    public string IdleSubtitle => Settings.AutoImport ? Loc.T("Insert an SD card to import it into a project.") : Loc.T("Click Import next to a card to import it.");
    public bool HasCards => Cards.Count > 0;
    public bool HasRecent => Recent.Count > 0;
    public bool IsBusy => _activeJob is not null || _analyzing is not null || _migrationStatus is not null;
    public bool IsMigrating => _migrationStatus is not null;
    public StatusViewModel? MigrationStatus => _migrationStatus;

    /// <summary>"Notch 1.2.0" (Settings). CI sets the version from the release tag; other builds are "0.0.0-dev".</summary>
    public string VersionText => s_versionText;

    private static readonly string s_versionText = MakeVersionText();

    private static string MakeVersionText()
    {
        var version = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        version = version.Split('+')[0]; // Without the commit .NET adds.
        return version.Length == 0 || version.StartsWith("0.0.0", StringComparison.Ordinal) ? Loc.T("Notch (test build)") : $"Notch {version}";
    }

    public string ProjectsFolderName => Path.GetFileName(PathUtil.Normalize(Settings.ProjectsFolder)) is { Length: > 0 } name ? name : Settings.ProjectsFolder;

    public int SelectedYear
    {
        get => _selectedYear;
        set
        {
            if (!SetProperty(ref _selectedYear, value)) return;
            OnPropertyChanged(nameof(CanMoveYear));
            ((RelayCommand)MoveYearCommand).RaiseCanExecuteChanged();
        }
    }

    /// <summary>"Photos: 2026 › Photo › …" and "Videos: …": where a new project's photo and video go (Settings › Projects folder).</summary>
    public string FolderStructureSummary
    {
        get
        {
            var photo = FolderStructureFor(FolderStructure.Branch.Photo);
            var video = FolderStructureFor(FolderStructure.Branch.Video);
            if (HasSeparateFolders)
            {
                photo = photo.WithoutMediaType;
                video = video.WithoutMediaType;
            }
            var lines = new List<string>
            {
                Loc.F("Photos: {0}", string.Join(" › ", photo.ExamplePath(FolderStructure.Branch.Photo))),
                Loc.F("Videos: {0}", string.Join(" › ", video.ExamplePath(FolderStructure.Branch.Video))),
            };
            if (Settings.SeparateVideosFolder is { } videos)
            {
                lines.Add(Loc.F("Videos are saved in {0}. Photo and Video folders are left out because photos and videos go to different folders.", videos));
            }
            return string.Join(Environment.NewLine, lines);
        }
    }

    /// <summary>The folder holding new projects' photos or videos by default.</summary>
    public string DefaultRoot(FolderStructure.Branch branch) =>
        branch == FolderStructure.Branch.Photo ? Settings.ProjectsFolder : Settings.SeparateVideosFolder ?? Settings.ProjectsFolder;

    /// <summary>Photos and videos go to different folders, so the Photo / Video level is left out.</summary>
    public bool HasSeparateFolders => Settings.HasSeparateVideosFolder;

    private FolderStructure FolderStructureFor(FolderStructure.Branch branch) => Library.Structure(branch, DefaultRoot(branch));

    public bool CanMoveYear => !IsMigrating && _activeJob is null && Years.Contains(SelectedYear);
    public bool HasYears => Years.Count > 0;

    public bool StartWithWindows
    {
        get => StartupRegistration.IsEnabled;
        set
        {
            try { StartupRegistration.SetEnabled(value); }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                Log.Write($"Couldn’t change Start with Windows: {error.Message}");
            }
            OnPropertyChanged();
        }
    }

    public ICommand CancelAnalysisCommand { get; }
    public ICommand CancelImportCommand { get; }
    public ICommand CancelMigrationCommand { get; }
    public ICommand OpenProjectsFolderCommand { get; }
    public ICommand OpenSettingsCommand { get; }
    public ICommand OpenLogCommand { get; }
    public ICommand QuitCommand { get; }
    /// <summary>Settings › Language: starts Notch again, in the chosen language.</summary>
    public ICommand RestartCommand { get; }
    public ICommand ChangeProjectsFolderCommand { get; }
    public ICommand ChangeVideosFolderCommand { get; }
    public ICommand KeepVideosWithPhotosCommand { get; }
    public ICommand MoveYearCommand { get; }
    public ICommand ForgetImportedFilesCommand { get; }
    public ICommand ForgetCameraNamesCommand { get; }
    public ICommand ClearHistoryCommand { get; }

    public event Action? SettingsRequested;
    /// <summary>True while a folder picker opened from the panel is up, so the panel stays open behind it.</summary>
    public event Action<bool>? PanelDialogOpen;
    public event Action? QuitRequested;
    public event Action? RestartRequested;
    /// <summary>Raised when the number of cards waiting for a project changes (for the tray icon).</summary>
    public event Action<int>? WaitingCountChanged;

    // ------------------------------------------------------------------ Starting

    /// <summary>Starts watching drives and reads cards that are already connected.</summary>
    public void Start()
    {
        Library.Library(Settings.ProjectsFolder);
        // Projects you moved to these folders by hand.
        Library.AdoptMovedProjects(Settings.ProjectsFolder, FolderStructure.Branch.Photo);
        if (Settings.SeparateVideosFolder is { } videos) Library.AdoptMovedProjects(videos, FolderStructure.Branch.Video);
        _watcher = new DriveWatcher();
        _watcher.Changed += (arrived, removed) =>
        {
            foreach (var root in removed) DriveRemoved(root);
            Library.RefreshLocations(); // A drive with moved projects may have been connected.
            RefreshCards();
            if (Settings.AutoImport)
            {
                foreach (var root in arrived)
                {
                    if (_connected.FirstOrDefault(v => string.Equals(v.Root, root, StringComparison.OrdinalIgnoreCase)) is { } volume)
                    {
                        PrepareImport(volume);
                    }
                }
            }
        };
        RefreshCards();
        RefreshYears();
        if (Settings.AutoImport)
        {
            foreach (var volume in _connected.ToList()) PrepareImport(volume);
        }
    }

    // ------------------------------------------------------------------ Cards

    private bool IsEligible(VolumeInfo volume)
    {
        // Not the drive the projects folder is on.
        return volume.LooksLikeMemoryCard && !PathUtil.IsInside(Settings.ProjectsFolder, volume.Root);
    }

    public CardStatus StatusOf(VolumeInfo volume)
    {
        if (_activeJob?.Volume.Id == volume.Id) return CardStatus.Importing;
        if (_importQueue.Any(j => j.Volume.Id == volume.Id)) return CardStatus.Queued;
        if (_drafts.Any(d => d.Volume.Id == volume.Id)) return CardStatus.NeedsProject;
        if (_analyzing?.Id == volume.Id || _analysisQueue.Any(v => v.Id == volume.Id)) return CardStatus.Reading;
        return CardStatus.Idle;
    }

    /// <summary>Re-reads connected drives and updates the card list.</summary>
    public void RefreshCards()
    {
        _connected = VolumeInspector.MountedVolumes().Where(IsEligible).ToList();
        SyncCards();
    }

    private void SyncCards()
    {
        foreach (var card in Cards.ToList())
        {
            if (_connected.All(v => v.Id != card.Volume.Id)) Cards.Remove(card);
        }
        foreach (var volume in _connected)
        {
            var card = Cards.FirstOrDefault(c => c.Volume.Id == volume.Id);
            if (card is null)
            {
                var v = volume;
                card = new CardViewModel(volume,
                    new RelayCommand(() => PrepareImport(Cards.FirstOrDefault(c => c.Volume.Id == v.Id)?.Volume ?? v)),
                    new RelayCommand(() => Eject(Cards.FirstOrDefault(c => c.Volume.Id == v.Id)?.Volume ?? v, announce: false)));
                Cards.Add(card);
            }
            else
            {
                card.Update(volume);
            }
            card.Status = StatusOf(volume);
            card.Detail = LastImport(volume) is { } last
                ? Loc.F("Imported {0}", Relative.Format(last.Date))
                : (volume.Capacity is long c ? Format.Bytes(c) + " · " : "") + Loc.T("Not imported yet");
        }
        OnPropertyChanged(nameof(HasCards));
    }

    private void DriveRemoved(string root)
    {
        bool Matches(VolumeInfo v) => string.Equals(v.Root, root, StringComparison.OrdinalIgnoreCase);
        _analysisQueue.RemoveAll(Matches);
        _importQueue.RemoveAll(j => Matches(j.Volume));
        _drafts.RemoveAll(d => Matches(d.Volume));
        if (_analyzing is { } analyzing && Matches(analyzing)) _analysisCancel?.Cancel();
        if (_activeJob is { } job && Matches(job.Volume))
        {
            _importStopReason ??= Loc.T("The card was removed before the import finished. Insert it again to finish.");
            _importCancel?.Cancel();
        }
        DraftsChanged();
    }

    // ------------------------------------------------------------------ Step 1: read the card

    /// <summary>Reads the card, then asks which project its files belong to.</summary>
    public void PrepareImport(VolumeInfo volume)
    {
        if (StatusOf(volume) != CardStatus.Idle) return;
        _analysisQueue.Add(volume);
        SyncCards();
        StartNextAnalysis();
    }

    private void StartNextAnalysis()
    {
        if (_analyzing is not null) return;
        while (_analysisQueue.Count > 0)
        {
            var volume = _analysisQueue[0];
            _analysisQueue.RemoveAt(0);
            if (Directory.Exists(volume.Root))
            {
                Analyze(volume);
                return;
            }
        }
    }

    private async void Analyze(VolumeInfo volume)
    {
        _analyzing = volume;
        var status = new StatusViewModel(TaskKind.Reading, Loc.T("Reading card"), volume.DisplayName, CancelAnalysisCommand)
        {
            Line1Left = Loc.T("Looking for photos and videos…"),
        };
        AddTask(status);
        var ledger = Library.Ledger(volume.CardId);
        var cancellation = new CancellationTokenSource();
        _analysisCancel = cancellation;
        SyncCards();

        CardAnalysis? analysis = null;
        Exception? failure = null;
        try
        {
            analysis = await Task.Run(() => new CardAnalyzer().Analyze(volume.Root, ledger.Contains, (done, total) =>
            {
                if (done % 20 != 0 && done != total) return;
                _dispatcher.InvokeAsync(() =>
                {
                    status.IsIndeterminate = false;
                    status.Progress = total == 0 ? 100 : 100.0 * done / total;
                    status.Line1Left = Loc.T("Finding shoot dates and cameras") + " · " + Loc.Plural(total, "{1:N0} of {0:N0} file", "{1:N0} of {0:N0} files", done);
                });
            }, cancellation.Token));
        }
        catch (Exception error)
        {
            failure = error;
        }

        _analyzing = null;
        _analysisCancel = null;
        RemoveTask(status);
        AnalysisFinished(volume, analysis, failure);
        StartNextAnalysis();
        SyncCards();
    }

    private void AnalysisFinished(VolumeInfo volume, CardAnalysis? analysis, Exception? failure)
    {
        if (failure is OperationCanceledException) return;
        if (failure is not null || analysis is null)
        {
            var message = failure?.Message ?? Loc.T("Unknown error.");
            Log.Write($"Couldn’t read “{volume.DisplayName}”: {message}");
            Record(Outcome.Failed, volume.Name, volume, null, null, message);
            Notify(Loc.F("Couldn’t read “{0}”", volume.Name), message);
            return;
        }
        if (analysis.IsEmpty)
        {
            var detail = analysis.AlreadyImported > 0
                ? Loc.Plural(analysis.AlreadyImported, "The {0:N0} file on it was imported before.", "All {0:N0} files on it were imported before.")
                : Loc.T("It has no photos, videos or audio.");
            Log.Write($"“{volume.DisplayName}”: nothing new. {detail}");
            Notify(Loc.F("Nothing new on “{0}”", volume.Name), detail);
            if (Settings.EjectWhenDone && analysis.AlreadyImported > 0) Eject(volume, announce: true);
            return;
        }

        Library.RefreshLocations();
        var names = new Dictionary<string, string>();
        foreach (var model in analysis.CameraModels) names[model] = Library.CameraName(model, analysis.MakeFor(model));
        if (analysis.HasUnknownCamera)
        {
            names[""] = Library.CameraNameForCard(volume.CardId)
                ?? (analysis.CameraModels.Count == 1 ? names[analysis.CameraModels[0]] : null)
                ?? Loc.T("Camera");
        }
        var draft = new ImportDraftViewModel(volume, analysis, PinnedProjects(), Library.RecentProjects(), Library.Shoots.Open, names, StartImport, Dismiss, DraftServices);
        _drafts.Add(draft);
        DraftsChanged();
        Log.Write($"Read “{volume.DisplayName}”: {analysis.Items.Count} new files on {draft.Days.Count} shoot day(s), {analysis.AlreadyImported} imported before");
        Notify(Loc.F("“{0}” is ready to import", volume.Name),
            Loc.F("{0}, {1}. Click to choose the project.", Format.Count(draft.Days.Count, "shoot day"), Format.Count(analysis.Items.Count, "new file")));
    }

    // ------------------------------------------------------------------ Step 2: the user picks projects

    private void Dismiss(ImportDraftViewModel draft)
    {
        _drafts.Remove(draft);
        DraftsChanged();
    }

    private void StartImport(ImportDraftViewModel draft)
    {
        if (!draft.IsReady) return;
        Library.RefreshLocations();
        var projects = draft.ResolveProjects(Library, DefaultRoot(FolderStructure.Branch.Photo), DefaultRoot(FolderStructure.Branch.Video));
        if (projects is null)
        {
            var folders = Settings.SeparateVideosFolder is { } videos ? Loc.F("{0} or {1}", Settings.ProjectsFolder, videos) : Settings.ProjectsFolder;
            _dialogs.Alert(Loc.T("The projects folder isn’t available"),
                Loc.F("{0} can’t be used. If it’s on an external drive, connect it, or choose another folder in Settings.", folders));
            return;
        }
        // Each file needs its folder's drive: the photos' or the videos'.
        var offline = draft.Analysis.Items
            .Select(item => projects.TryGetValue(item.Day, out var project)
                && (item.Kind == MediaKind.Photo ? project.RootPath : project.VideoRoot).Length == 0 ? project : null)
            .FirstOrDefault(project => project is not null);
        if (offline is not null)
        {
            _dialogs.Alert(Loc.T("Connect the drive"), Loc.F("“{0}” is on a drive that isn’t connected. Connect it and click Import again.", offline.Name));
            return;
        }

        var plan = ProjectLayout.Plan(draft.Analysis.Items, projects, draft.CameraNameFor);
        Library.RememberCameraNames(draft.CameraNames, draft.Volume.CardId);
        var (started, continued) = draft.ShootsUsed;
        foreach (var name in started) Library.Shoots.Start(name);
        foreach (var name in continued) Library.Shoots.MarkUsed(name);
        foreach (var folder in draft.FoldersUsed) Library.Shoots.Remember(folder);
        Pin(draft.NewProjectsToPin(projects));
        _drafts.Remove(draft);
        DraftsChanged();
        if (plan.Items.Count == 0) return;

        var used = projects.Values.Distinct().OrderBy(p => p.StartDay).ToList();
        string? primaryFolder = null;
        if (used.Count > 0)
        {
            var first = used[0];
            var hasPhotos = draft.Analysis.Items.Any(i => i.Kind == MediaKind.Photo && projects.TryGetValue(i.Day, out var p) && p.Id == first.Id);
            primaryFolder = hasPhotos ? ProjectLayout.PhotoFolder(first) : ProjectLayout.VideoFolder(first);
        }
        _importQueue.Add(new ImportJob(draft.Volume, plan, used, primaryFolder));
        StartNextImport();
    }

    // ------------------------------------------------------------------ Step 3: copy

    private void CancelImport()
    {
        _importStopReason = Loc.T("Cancelled. Files copied so far were kept.");
        _importCancel?.Cancel();
    }

    private void StartNextImport()
    {
        // Imports wait while a year is being moved, in case they belong to that year.
        while (_activeJob is null && _migrationStatus is null && _importQueue.Count > 0)
        {
            var job = _importQueue[0];
            _importQueue.RemoveAt(0);
            if (Directory.Exists(job.Volume.Root))
            {
                RunImport(job);
            }
            else
            {
                Notify(Loc.F("Couldn’t import “{0}”", job.Volume.Name), Loc.T("The card was removed. Insert it again to import."));
            }
        }
        SyncCards();
    }

    private async void RunImport(ImportJob job)
    {
        _activeJob = job;
        _importStopReason = null;
        var status = new StatusViewModel(TaskKind.Importing, Loc.T("Importing"), $"{job.Volume.Name} → {job.Title}", CancelImportCommand);
        AddTask(status, first: true);
        // Projects moved to another drive are imported there; if it isn't connected, the copy stops with "connect the drive".
        var roots = job.Projects.Select(p => p.RootPath).Distinct(PathUtil.Comparer).ToList();
        var destination = roots.Count == 1 ? roots[0] : Settings.ProjectsFolder;
        var cancellation = new CancellationTokenSource();
        _importCancel = cancellation;
        UpdateCanMove();
        SyncCards();
        Log.Write($"Importing “{job.Volume.DisplayName}” into {job.Title}: {Format.Count(job.Plan.FileCount, "file")}, {Format.Bytes(job.Plan.ByteCount)}");

        BackupResult? result = null;
        Exception? failure = null;
        try
        {
            result = await Task.Run(() =>
            {
                using var awake = KeepAwake.Begin();
                return new BackupEngine().Copy(job.Plan.Items, job.Volume.Root, destination, job.Plan.FoldersToCreate,
                    progress: p => _dispatcher.InvokeAsync(() =>
                        status.ShowCopyProgress(p, Loc.T("Checking the project folders…"), Loc.T("Everything is already in the project."))),
                    cancellation: cancellation.Token);
            });
        }
        catch (Exception error)
        {
            failure = error;
        }

        _activeJob = null;
        _importCancel = null;
        RemoveTask(status);
        if (result is not null) ImportSucceeded(job, result);
        else ImportFailed(job, failure);
        _importStopReason = null;
        UpdateCanMove();
        StartNextImport();
    }

    private void ImportSucceeded(ImportJob job, BackupResult result)
    {
        var ledger = Library.Ledger(job.Volume.CardId);
        foreach (var file in result.ProcessedFiles) ledger.Record(file.Source, file.Destination);
        Library.SaveLedger(ledger, job.Volume.CardId);
        Library.MarkUsed(job.Projects);
        // A new project pinned in the panel is known now: open panels offer it.
        if (job.Projects.Any(p => Settings.PinnedProjects.Contains(p.Id))) PinsChanged();

        var copied = $"{Format.Count(result.FilesCopied, "file")} ({Format.Bytes(result.BytesCopied)})";
        var lines = new List<string>
        {
            $"Imported “{job.Volume.DisplayName}” into {job.Title}: {copied} copied, {result.FilesAlreadyBackedUp} already there, {result.Failures.Count} failed",
        };
        lines.AddRange(job.Projects.Select(p => $"    {p.Name}: {ProjectLayout.PhotoFolder(p)} | {ProjectLayout.VideoFolder(p)}"));
        lines.AddRange(result.Failures.Take(500).Select(f => $"    FAILED {f.RelativePath}: {f.Message}"));
        Log.Write(lines);
        HandOffPhotos(result);

        if (result.IsComplete)
        {
            Record(Outcome.Completed, job.Title, job.Volume, result, job.PrimaryFolder, projects: job.Projects);
            Notify(Loc.T("Import complete"), Loc.F("Copied {0} from “{1}” into {2}.", copied, job.Volume.Name, job.Title));
            var moreForThisCard = _importQueue.Any(j => j.Volume.Id == job.Volume.Id) || _drafts.Any(d => d.Volume.Id == job.Volume.Id);
            if (Settings.EjectWhenDone && !moreForThisCard) Eject(job.Volume, announce: true);
        }
        else
        {
            Record(Outcome.CompletedWithErrors, job.Title, job.Volume, result, job.PrimaryFolder, projects: job.Projects);
            Notify(Loc.T("Import finished with problems"), Loc.Plural(result.Failures.Count,
                "Copied {1} into {2}, but {0:N0} file couldn’t be copied. Open the log for details.",
                "Copied {1} into {2}, but {0:N0} files couldn’t be copied. Open the log for details.", copied, job.Title));
        }
    }

    /// <summary>
    /// Opens the folders that received new photos in the app chosen in Settings, which then shows its own
    /// import window. Never affects the import itself.
    /// </summary>
    private void HandOffPhotos(BackupResult result)
    {
        var app = Settings.PhotoApp;
        var folders = PhotoHandoff.Folders(result);
        if (app == PhotoApp.None || folders.Count == 0) return;
        var photos = Format.Count(PhotoHandoff.PhotoCount(result), "new photo");
        var title = PhotoApps.Title(app);
        var (outcome, error) = PhotoApps.Open(app, folders);
        switch (outcome)
        {
            case PhotoAppOpenResult.Opened:
                Log.Write($"Opened {photos} in {title}: {string.Join(", ", folders)}");
                break;
            case PhotoAppOpenResult.NotInstalled:
                Log.Write($"{title} isn’t installed, so the {photos} weren’t opened in it.");
                Notify(Loc.F("{0} not found", title), Loc.F("Notch couldn’t find {0} on this PC, so the new photos weren’t opened in it. You can choose another app in Settings.", title));
                break;
            default:
                Log.Write($"Couldn’t open the {photos} in {title}: {error}");
                break;
        }
    }

    private void ImportFailed(ImportJob job, Exception? error)
    {
        Outcome outcome;
        string message;
        if (error is OperationCanceledException)
        {
            outcome = Outcome.Cancelled;
            message = _importStopReason ?? Loc.T("Cancelled. Files copied so far were kept.");
        }
        else if (error is BackupException { Kind: BackupErrorKind.SourceDisappeared })
        {
            outcome = Outcome.Failed;
            message = Loc.T("The card was removed before the import finished. Insert it again to finish.");
        }
        else
        {
            outcome = Outcome.Failed;
            message = error?.Message ?? Loc.T("Unknown error.");
        }
        Log.Write($"Import of “{job.Volume.DisplayName}” into {job.Title} stopped: {message}");
        Record(outcome, job.Title, job.Volume, null, job.PrimaryFolder, message);
        Notify(outcome == Outcome.Cancelled ? Loc.T("Import stopped") : Loc.T("Import failed"), message);
    }

    // ------------------------------------------------------------------ Moving a year

    /// <summary>Settings › Move a year: from the separate videos folder rather than the projects folder.</summary>
    public bool YearsFromVideos
    {
        get => _yearsFromVideos && Settings.HasSeparateVideosFolder;
        set
        {
            if (SetProperty(ref _yearsFromVideos, value)) RefreshYears();
        }
    }

    public IReadOnlyList<EnumChoice<bool>> YearSourceChoices { get; } = [new(false, Loc.T("Photos folder")), new(true, Loc.T("Videos folder"))];

    public string NoYearsText => YearsFromVideos
        ? Loc.T("There are no year folders in the videos folder yet.")
        : Loc.T("There are no year folders in the projects folder yet.");

    private string YearsRoot => YearsFromVideos ? Settings.SeparateVideosFolder! : Settings.ProjectsFolder;

    public void RefreshYears()
    {
        OnPropertyChanged(nameof(FolderStructureSummary));
        OnPropertyChanged(nameof(YearsFromVideos));
        OnPropertyChanged(nameof(NoYearsText));
        var years = YearMigrator.Years(YearsRoot, Library.YearStructures(YearsRoot));
        if (!Years.SequenceEqual(years))
        {
            Years.Clear();
            foreach (var year in years) Years.Add(year);
        }
        if (!Years.Contains(SelectedYear) && Years.Count > 0) SelectedYear = Years[0];
        OnPropertyChanged(nameof(HasYears));
        UpdateCanMove();
    }

    private void UpdateCanMove()
    {
        OnPropertyChanged(nameof(CanMoveYear));
        OnPropertyChanged(nameof(IsMigrating));
        OnPropertyChanged(nameof(MigrationStatus));
        OnPropertyChanged(nameof(IsBusy));
        ((RelayCommand)MoveYearCommand).RaiseCanExecuteChanged();
    }

    /// <summary>Asks where to move <paramref name="year"/>, confirms, then moves it in the background.</summary>
    public void MoveYear(int year)
    {
        if (_migrationStatus is not null) return;
        var yearText = year.ToString("0000", System.Globalization.CultureInfo.InvariantCulture);
        if (_activeJob is not null || _importQueue.Count > 0)
        {
            _dialogs.Alert(Loc.T("Wait for the import to finish"), Loc.F("{0} can be moved once the current import is done.", yearText));
            return;
        }

        var destinationRoot = _dialogs.PickFolder(
            Loc.F("Choose a folder on the drive to move {0} to (for example a Projects folder on your SSD)", yearText),
            Settings.LastMigrationPath);
        if (destinationRoot is null) return;
        var sourceRoot = YearsRoot;
        if (PathUtil.AreSame(destinationRoot, sourceRoot))
        {
            _dialogs.Alert(Loc.T("Choose another folder"), Loc.F("{0} is already in that folder. Pick a folder on the other drive.", yearText));
            return;
        }

        var driveName = DriveName(destinationRoot);
        // The year folder as it's named ("2026", or "Leto 2026" with a structure that names it so).
        var folderName = YearMigrator.YearFolderNames(year, Library.YearStructures(sourceRoot))
            .FirstOrDefault(name => Directory.Exists(Path.Combine(sourceRoot, name))) ?? yearText;
        var target = Path.Combine(destinationRoot, folderName);
        var confirmed = _dialogs.Confirm(
            Loc.F("Move {0} to “{1}”?", yearText, driveName),
            Loc.F("Everything in {0}, including photos, videos and editing projects, is copied to {1}. Each file is checked against the original and then deleted from this PC.", Path.Combine(sourceRoot, folderName), target)
            + "\n\n"
            + Loc.F("Projects from {0} will open from “{1}” from now on. New projects still go to this PC. Editing projects that link to these files (Premiere Pro, DaVinci Resolve, …) may ask you to relink them once.", yearText, driveName),
            Loc.T("Move"));
        if (!confirmed) return;

        Settings.LastMigrationPath = destinationRoot;
        StartMigration(year, sourceRoot, destinationRoot, driveName);
    }

    private static string DriveName(string path)
    {
        var drive = LibraryLocator.DriveContaining(path);
        try
        {
            if (drive is { IsReady: true } && drive.VolumeLabel.Length > 0) return drive.VolumeLabel;
        }
        catch (IOException) { }
        return drive?.Name.TrimEnd('\\') ?? path;
    }

    private void CancelMigration()
    {
        _migrationStopReason = Loc.T("Stopped. Files already moved are on the drive and the rest are still on this PC. Move the year again to finish.");
        _migrationCancel?.Cancel();
    }

    private async void StartMigration(int year, string sourceRoot, string destinationRoot, string driveName)
    {
        var yearText = year.ToString("0000", System.Globalization.CultureInfo.InvariantCulture);
        var status = new StatusViewModel(TaskKind.Moving, Loc.F("Moving {0}", yearText), Loc.F("To “{0}”", driveName), CancelMigrationCommand)
        {
            Note = Loc.T("Each file is deleted from this PC once its copy is verified."),
        };
        _migrationStatus = status;
        _migrationStopReason = null;
        AddTask(status);
        UpdateCanMove();
        var cancellation = new CancellationTokenSource();
        _migrationCancel = cancellation;
        Log.Write($"Moving {yearText} from {sourceRoot} to {destinationRoot}");
        Notify(Loc.F("Moving {0} to “{1}”", yearText, driveName), Loc.T("Keep the drive connected until it’s finished."));

        var structures = Library.YearStructures(sourceRoot);
        MigrationResult? result = null;
        Exception? failure = null;
        try
        {
            result = await Task.Run(() =>
            {
                using var awake = KeepAwake.Begin();
                return YearMigrator.MoveYear(year, sourceRoot, destinationRoot,
                    p => _dispatcher.InvokeAsync(() => status.ShowCopyProgress(p, Loc.T("Checking what’s already on the drive…"), Loc.T("Everything is already on the drive."))),
                    cancellation.Token, structures);
            });
        }
        catch (Exception error)
        {
            failure = error;
        }

        _migrationStatus = null;
        _migrationCancel = null;
        RemoveTask(status);

        if (result is not null)
        {
            var relinked = Library.MoveProjects(year, sourceRoot, destinationRoot);
            var moved = $"{Format.Count(result.FilesMoved + result.DuplicatesRemoved, "file")} ({Format.Bytes(result.BytesMoved)})";
            var lines = new List<string>
            {
                $"Moved {yearText} to {result.Destination}: {result.FilesMoved} copied, {result.DuplicatesRemoved} already there, " +
                $"{result.Failures.Count} failed, {result.ItemsLeftBehind} left on this PC; {relinked} project(s) now open from {driveName}",
            };
            lines.AddRange(result.Failures.Take(500).Select(f => $"    FAILED {f.RelativePath}: {f.Message}"));
            Log.Write(lines);
            RecordMigration(result.IsComplete ? Outcome.Completed : Outcome.CompletedWithErrors, yearText, driveName, result.Destination, result, null);
            if (result.IsComplete)
            {
                Notify(Loc.F("{0} moved to “{1}”", yearText, driveName), Loc.F("Moved {0}. Projects from {1} now open from the drive.", moved, yearText));
            }
            else
            {
                Notify(Loc.F("{0} moved, with exceptions", yearText), Loc.F("Moved {0}.", moved) + " " + Loc.Plural(result.Failures.Count + result.ItemsLeftBehind,
                    "{0:N0} item stayed on this PC. Open the log for details.", "{0:N0} items stayed on this PC. Open the log for details."));
            }
        }
        else
        {
            var cancelled = failure is OperationCanceledException;
            var message = cancelled ? _migrationStopReason ?? Loc.T("Stopped. Move the year again to finish.") : failure?.Message ?? Loc.T("Unknown error.");
            Log.Write($"Moving {yearText} stopped: {message}");
            RecordMigration(cancelled ? Outcome.Cancelled : Outcome.Failed, yearText, driveName, Path.Combine(destinationRoot, yearText), null, message);
            Notify(cancelled ? Loc.T("Move stopped") : Loc.F("Couldn’t move {0}", yearText), message);
        }
        _migrationStopReason = null;
        RefreshYears();
        UpdateCanMove();
        StartNextImport();
    }

    // ------------------------------------------------------------------ History

    private HistoryEntry? LastImport(VolumeInfo volume) =>
        _history.FirstOrDefault(e => e.CardId == volume.CardId && e.Outcome is Outcome.Completed or Outcome.CompletedWithErrors);

    private void Record(Outcome outcome, string title, VolumeInfo volume, BackupResult? result, string? folder, string? message = null,
        IReadOnlyList<ProjectInfo>? projects = null) =>
        AppendHistory(new HistoryEntry
        {
            ProjectIds = projects is { Count: > 0 } ? projects.Select(p => p.Id).ToList() : null,
            Title = title,
            CardName = volume.Name,
            CardId = volume.CardId,
            Outcome = outcome,
            Kind = HistoryKind.CardImport,
            FilesCopied = result?.FilesCopied ?? 0,
            BytesCopied = result?.BytesCopied ?? 0,
            FilesAlreadyBackedUp = result?.FilesAlreadyBackedUp ?? 0,
            FailedFiles = result?.Failures.Count ?? 0,
            Message = message,
            FolderPath = folder,
        });

    private void RecordMigration(Outcome outcome, string yearText, string driveName, string folder, MigrationResult? result, string? message) =>
        AppendHistory(new HistoryEntry
        {
            Title = Loc.F("Moved {0}", yearText),
            CardName = driveName,
            Outcome = outcome,
            Kind = HistoryKind.Migration,
            FilesCopied = result is null ? 0 : result.FilesMoved + result.DuplicatesRemoved,
            BytesCopied = result?.BytesMoved ?? 0,
            FilesAlreadyBackedUp = result?.DuplicatesRemoved ?? 0,
            FailedFiles = result is null ? 0 : result.Failures.Count + result.ItemsLeftBehind,
            Message = message,
            FolderPath = folder,
        });

    private void AppendHistory(HistoryEntry entry)
    {
        _history.Insert(0, entry);
        if (_history.Count > HistoryLimit) _history.RemoveRange(HistoryLimit, _history.Count - HistoryLimit);
        if (_historyFile is not null)
        {
            try { Json.WriteFile(_historyFile, _history); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        RefreshRecent();
    }

    private void RefreshRecent()
    {
        Recent.Clear();
        foreach (var entry in _history.Take(3))
        {
            var e = entry;
            Recent.Add(new HistoryItemViewModel(entry, new RelayCommand(() => Reveal(e)), PinStateFor(entry)));
        }
        OnPropertyChanged(nameof(HasRecent));
        SyncCards();
    }

    private void ClearHistory()
    {
        _history.Clear();
        if (_historyFile is not null)
        {
            try { File.Delete(_historyFile); } catch (IOException) { }
        }
        RefreshRecent();
    }

    // ------------------------------------------------------------------ Actions

    public async void Eject(VolumeInfo volume, bool announce)
    {
        var error = await Ejector.EjectAsync(volume.Root);
        if (error is null)
        {
            if (announce) Notify(Loc.F("“{0}” ejected", volume.Name), Loc.T("It’s safe to remove the card."));
        }
        else
        {
            Notify(Loc.F("Couldn’t eject “{0}”", volume.Name), error);
        }
        RefreshCards();
    }

    private void OpenProjectsFolder()
    {
        var folder = Settings.ProjectsFolder;
        Shell.Open(Directory.Exists(folder) ? folder : Path.GetDirectoryName(folder) ?? folder);
    }

    private void Reveal(HistoryEntry entry)
    {
        if (entry.FolderPath is { } path && Directory.Exists(path)) Shell.Open(path);
        else OpenProjectsFolder();
    }

    private void OpenLog()
    {
        if (Log.FilePath is null) return;
        if (!File.Exists(Log.FilePath))
        {
            try { File.WriteAllText(Log.FilePath, ""); } catch (IOException) { }
        }
        Shell.Open(Log.FilePath);
    }

    // ------------------------------------------------------------------ Folder structure

    /// <summary>An editor for the structures new projects' photos and videos get (Settings › Folder structure…).</summary>
    public FolderStructuresEditor CreateFolderStructureEditor() =>
        new(FolderStructureFor(FolderStructure.Branch.Photo), FolderStructureFor(FolderStructure.Branch.Video), HasSeparateFolders, SaveFolderStructures);

    /// <summary>Saves the structures for new projects; alerts and returns false when a projects folder can't be written.</summary>
    private bool SaveFolderStructures(FolderStructure photo, FolderStructure video)
    {
        var photoRoot = DefaultRoot(FolderStructure.Branch.Photo);
        var videoRoot = DefaultRoot(FolderStructure.Branch.Video);
        if (!Library.SetStructure(photo, FolderStructure.Branch.Photo, photoRoot) || !Library.SetStructure(video, FolderStructure.Branch.Video, videoRoot))
        {
            var folders = HasSeparateFolders ? $"{photoRoot} / {videoRoot}" : photoRoot;
            _dialogs.Alert(Loc.T("The folder structure wasn’t saved"),
                Loc.F("{0} can’t be written. If it’s on an external drive, connect it and try again.", folders));
            return false;
        }
        Log.Write(
            "Folder structure for new projects:",
            $"    Photos ({photoRoot}): {string.Join("\\", photo.ExamplePath(FolderStructure.Branch.Photo))}",
            $"    Videos ({videoRoot}): {string.Join("\\", video.ExamplePath(FolderStructure.Branch.Video))}");
        OnPropertyChanged(nameof(FolderStructureSummary));
        return true;
    }

    /// <summary>Settings › Videos: a separate projects folder for videos. New projects put their videos there.</summary>
    private void ChangeVideosFolder()
    {
        var folder = _dialogs.PickFolder(Loc.T("Choose a folder for videos. Videos of new projects go here, with their own folder structure."),
            Settings.SeparateVideosFolder ?? Settings.ProjectsFolder);
        if (folder is null) return;
        var videos = Library.UseProjectsFolder(folder, FolderStructure.Branch.Video);
        Settings.VideosFolder = PathUtil.AreSame(videos, Settings.ProjectsFolder) ? "" : videos;
        ExplainYearFolder(folder, videos);
    }

    /// <summary>What import drafts ask this model for.</summary>
    private ImportDraftServices DraftServices =>
        new(branch => Format.FolderName(PathUtil.Normalize(DefaultRoot(branch))), FinishShoot, ChooseOther, TogglePin);

    // ------------------------------------------------------------------ Pinned projects (1.5)

    /// <summary>The pinned projects Notch knows, most recently pinned first. (A new project is known once it's imported.)</summary>
    private IReadOnlyList<ProjectInfo> PinnedProjects() =>
        Settings.PinnedProjects.Select(Library.Project).OfType<ProjectInfo>().ToList();

    private int PinnedCount => PinnedProjects().Count;

    /// <summary>Pins or unpins a project from the import panel.</summary>
    private void TogglePin(Guid id)
    {
        if (Settings.PinnedProjects.Contains(id)) Unpin([id]);
        else Pin([id]);
    }

    /// <summary>Pins projects, as many as there is room for (up to <see cref="ImportDraftViewModel.MaxPinned"/>).</summary>
    private void Pin(IReadOnlyList<Guid> ids)
    {
        var adding = ids.Where(id => !Settings.PinnedProjects.Contains(id)).Take(Math.Max(0, ImportDraftViewModel.MaxPinned - PinnedCount)).ToList();
        if (adding.Count == 0) return;
        Settings.PinnedProjects = [.. adding, .. Settings.PinnedProjects];
        PinsChanged();
    }

    private void Unpin(IReadOnlyList<Guid> ids)
    {
        Settings.PinnedProjects = Settings.PinnedProjects.Where(id => !ids.Contains(id)).ToList();
        PinsChanged();
    }

    /// <summary>Every open import panel and Recent show the new pins.</summary>
    private void PinsChanged()
    {
        var pinned = PinnedProjects();
        foreach (var draft in _drafts) draft.SetPinned(pinned);
        RefreshRecent();
    }

    /// <summary>Recent › pin: the import's projects, pinned (or unpinned) together. Null for entries without known projects.</summary>
    private PinState? PinStateFor(HistoryEntry entry)
    {
        if (entry is not { Kind: HistoryKind.CardImport, ProjectIds: { Count: > 0 } ids } || ids.Any(id => Library.Project(id) is null)) return null;
        var pinned = ids.All(Settings.PinnedProjects.Contains);
        var missing = ids.Count(id => !Settings.PinnedProjects.Contains(id));
        return new PinState(pinned, PinnedCount + missing <= ImportDraftViewModel.MaxPinned,
            new RelayCommand(() => { if (pinned) Unpin(ids); else Pin(ids); }));
    }

    /// <summary>
    /// Import panel › Other…: asks for the folder this day's photos go in, then, if the card has videos, the videos' folder
    /// (closing that one leaves them in their usual place). Runs once the project picker has closed.
    /// </summary>
    private void ChooseOther(ImportDraftViewModel draft, ShootDay day) =>
        _dispatcher.BeginInvoke(() =>
        {
            string? photos = null, videos = null;
            PanelDialogOpen?.Invoke(true);
            try
            {
                if (draft.HasPhotos)
                {
                    photos = _dialogs.PickFolder(
                        Loc.F("Where should the photos of {0} go? Notch makes the project’s folder (date and name) in it, or puts them straight in.", day.FolderDate),
                        DefaultRoot(FolderStructure.Branch.Photo));
                    if (photos is null)
                    {
                        draft.CancelOther(day);
                        return;
                    }
                }
                if (draft.HasVideos)
                {
                    videos = _dialogs.PickFolder(
                        draft.HasPhotos
                            ? Loc.T("Where should the videos go? Close this window to keep them in their usual place.")
                            : Loc.F("Where should the videos of {0} go? Notch makes the project’s folder (date and name) in it, or puts them straight in.", day.FolderDate),
                        photos ?? DefaultRoot(FolderStructure.Branch.Video));
                    if (videos is null && !draft.HasPhotos)
                    {
                        draft.CancelOther(day);
                        return;
                    }
                }
            }
            finally
            {
                PanelDialogOpen?.Invoke(false);
            }
            draft.SetOther(day, photos is null ? null : PathUtil.Normalize(photos), videos is null ? null : PathUtil.Normalize(videos));
        });

    // ------------------------------------------------------------------ Multi-day shoots

    /// <summary>Settings › Multi-day shoots.</summary>
    public ObservableCollection<ShootViewModel> Shoots { get; } = [];

    public bool HasShoots => Shoots.Count > 0;

    /// <summary>The import panel's or Settings' "hold to finish": the shoot leaves the import panel.</summary>
    public void FinishShoot(Guid id)
    {
        if (Library.Shoots.Shoot(id) is not { } shoot) return;
        Library.Shoots.Finish(id);
        Log.Write($"Finished the multi-day shoot “{shoot.Name}”");
    }

    public void ReopenShoot(Guid id) => Library.Shoots.Reopen(id);

    public void RefreshShoots()
    {
        Shoots.Clear();
        foreach (var shoot in Library.Shoots.All.OrderByDescending(s => s.LastUsed))
        {
            Shoots.Add(new ShootViewModel(shoot, new RelayCommand(() => FinishShoot(shoot.Id)), new RelayCommand(() => ReopenShoot(shoot.Id))));
        }
        OnPropertyChanged(nameof(HasShoots));
    }

    private void ChangeProjectsFolder()
    {
        var folder = _dialogs.PickFolder(Loc.T("Choose the projects folder. Year folders (2026, 2027, …) with your projects inside are created here."),
            Settings.ProjectsFolder);
        if (folder is null) return;
        var projects = Library.UseProjectsFolder(folder, FolderStructure.Branch.Photo);
        Settings.ProjectsFolder = projects;
        ExplainYearFolder(folder, projects);
    }

    /// <summary>A year folder was picked as a projects folder: says that the folder it is in is used.</summary>
    private void ExplainYearFolder(string picked, string used)
    {
        if (PathUtil.AreSame(picked, used)) return;
        var name = Format.FolderName(PathUtil.Normalize(picked));
        _dialogs.Alert(Loc.F("“{0}” is a year folder", name), Loc.F("Notch makes the year folders itself, so it uses the folder that “{0}” is in: {1}", name, used));
    }

    private void ForgetImportedFiles()
    {
        if (_dialogs.Confirm(Loc.T("Forget which files were imported?"),
                Loc.T("Every file on every card will be offered for import again. Files that are already in a project folder are still skipped when you pick the same project."),
                Loc.T("Forget")))
        {
            Library.ForgetImports();
        }
    }

    /// <summary>Quits, or restarts in another language; asks first while a card is being read or imported or a year moved.</summary>
    private void Leave(bool restart)
    {
        if (IsBusy)
        {
            var (title, message) = _migrationStatus is not null
                ? (Loc.T("A year is being moved"), Loc.T("If you quit now, files already moved stay on the drive and the rest stay on this PC. Move the year again to finish."))
                : (_activeJob is not null ? Loc.T("An import is in progress") : Loc.T("A card is being read"),
                   Loc.T("If you quit now, files copied so far are kept, and you can import the rest the next time the card is inserted."));
            if (!_dialogs.Confirm(title, message, restart ? Loc.T("Restart") : Loc.T("Quit"))) return;
            _importCancel?.Cancel();
            _analysisCancel?.Cancel();
            _migrationCancel?.Cancel();
        }
        if (restart) RestartRequested?.Invoke();
        else QuitRequested?.Invoke();
    }

    // ------------------------------------------------------------------ Helpers

    private void Notify(string title, string body)
    {
        if (Settings.NotificationsEnabled) _notify(title, body);
    }

    private void AddTask(StatusViewModel status, bool first = false)
    {
        if (first) Tasks.Insert(0, status);
        else Tasks.Add(status);
        UpdateIdleStatus();
    }

    private void RemoveTask(StatusViewModel status)
    {
        Tasks.Remove(status);
        UpdateIdleStatus();
    }

    private void DraftsChanged()
    {
        OnPropertyChanged(nameof(CurrentDraft));
        OnPropertyChanged(nameof(WaitingCount));
        OnPropertyChanged(nameof(MoreWaitingText));
        UpdateIdleStatus();
        SyncCards();
        WaitingCountChanged?.Invoke(_drafts.Count);
    }

    private void UpdateIdleStatus()
    {
        OnPropertyChanged(nameof(ShowIdle));
        OnPropertyChanged(nameof(IdleTitle));
        OnPropertyChanged(nameof(IdleSubtitle));
        OnPropertyChanged(nameof(IsBusy));
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _analysisCancel?.Cancel();
        _importCancel?.Cancel();
        _migrationCancel?.Cancel();
    }

    // ------------------------------------------------------------------ Self-test and previews

    /// <summary>Fills the model with sample data so every part of the UI shows (used by --self-test).</summary>
    public void LoadSampleState()
    {
        var volume = new VolumeInfo(@"E:\", "EOS_DIGITAL", "1A2B-3C4D", 64_000_000_000, true, false, true, true);
        _connected = [volume, volume with { Root = @"F:\", Label = "Untitled", Serial = "9C04-E1D7" }];

        SourceFile File(string path, long size, DateTime when) => new(Path.Combine(@"E:\", path), path, size, when, when);
        var day1 = new DateTime(2026, 11, 2, 10, 0, 0, DateTimeKind.Utc);
        var day2 = day1.AddDays(1);
        var items = new List<MediaItem>
        {
            new(File("DCIM/100CANON/IMG_0001.CR3", 30_000_000, day1), MediaKind.Photo, new ShootDay(2026, 11, 2), "Canon", "Canon EOS R5", []),
            new(File("DCIM/100CANON/MVI_0002.MP4", 900_000_000, day1), MediaKind.Video, new ShootDay(2026, 11, 2), "Canon", "Canon EOS R5", []),
            new(File("DCIM/101CANON/IMG_4410.CR3", 28_000_000, day2), MediaKind.Photo, new ShootDay(2026, 11, 3), "Canon", "Canon EOS R6", []),
            new(File("ZOOM0001.WAV", 120_000_000, day1), MediaKind.Audio, new ShootDay(2026, 11, 2), null, null, []),
        };
        var analysis = new CardAnalysis(items, 3, 1, []);
        var names = new Dictionary<string, string> { ["Canon EOS R5"] = "R5", ["Canon EOS R6"] = "R6", [""] = "Zoom H5" };
        var recent = new List<ProjectInfo>
        {
            new() { Name = "Product Shoot", StartDay = new ShootDay(2026, 10, 14), RootPath = Settings.ProjectsFolder },
            new() { Name = "Portraits Maja", StartDay = new ShootDay(2026, 10, 9), RootPath = "" },
        };
        Library.Shoots.Finish(Library.Shoots.Start("Poroka Novak 2025").Id);
        Library.Shoots.Remember(new OtherFolder(Path.Combine(Settings.ProjectsFolder, "Clients"), null, NewFolder: false));
        Library.Shoots.Start("AMD Koledar 2026");
        var draft = new ImportDraftViewModel(volume, analysis, [recent[0]], recent, Library.Shoots.Open, names, _ => { }, _ => { }, ImportDraftServices.None);
        draft.Days[0].ProjectName = "Ana Wedding";
        _drafts.Add(draft);
        _drafts.Add(draft);

        var importing = new StatusViewModel(TaskKind.Importing, Loc.T("Importing"), "EOS_DIGITAL → Ana Wedding", CancelImportCommand)
        {
            CopyStartedAt = DateTime.UtcNow.AddMinutes(-2),
        };
        importing.ShowCopyProgress(new BackupProgress(BackupPhase.Copying, 1950, 1204, 20_100_000_000, 12_400_000_000, 3, "DCIM/100CANON/IMG_1204.CR3"),
            "", "");
        Tasks.Add(importing);
        Tasks.Add(new StatusViewModel(TaskKind.Reading, Loc.T("Reading card"), "Untitled (F:)", CancelAnalysisCommand) { Line1Left = Loc.T("Looking for photos and videos…") });

        _history.Clear();
        _history.Add(new HistoryEntry { Title = "Ana Wedding", CardName = "EOS_DIGITAL", CardId = "1A2B-3C4D", Outcome = Outcome.Completed, FilesCopied = 312, BytesCopied = 4_100_000_000, Date = DateTime.UtcNow.AddDays(-1) });
        _history.Add(new HistoryEntry { Title = "Moved 2025", CardName = "SSD", Outcome = Outcome.Completed, Kind = HistoryKind.Migration, FilesCopied = 8812, BytesCopied = 412_000_000_000, Date = DateTime.UtcNow.AddDays(-3) });
        _history.Add(new HistoryEntry { Title = "NO NAME", CardName = "NO NAME", Outcome = Outcome.CompletedWithErrors, FilesCopied = 88, FailedFiles = 2, Date = DateTime.UtcNow.AddDays(-9) });

        Years.Clear();
        Years.Add(2025);
        Years.Add(2026);
        SelectedYear = 2025;
        OnPropertyChanged(nameof(HasYears));
        DraftsChanged();
        RefreshRecent();
        SyncCards();
    }
}
