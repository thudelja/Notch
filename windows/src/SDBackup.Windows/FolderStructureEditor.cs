using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using SDBackup.Core;

namespace SDBackup.Windows;

/// <summary>An entry in one of the editor's pickers.</summary>
public sealed record EnumChoice<T>(T Value, string Title);

/// <summary>
/// Settings › Folder structure…: the photos' and videos' structures for new projects, each in its own tab (PORTING.md
/// §2.1). The window binds to this.
/// </summary>
public sealed class FolderStructuresEditor : ObservableObject
{
    private readonly Func<FolderStructure, FolderStructure, bool> _save;
    private readonly bool _ready;
    private bool _showVideos;

    /// <param name="photo">The photos' structure to start from.</param>
    /// <param name="video">The videos' structure to start from.</param>
    /// <param name="separateFolders">Photos and videos go to different folders: the Photo / Video level is left out.</param>
    /// <param name="save">Saves both structures; false keeps the window open (a projects folder couldn't be written).</param>
    public FolderStructuresEditor(FolderStructure photo, FolderStructure video, bool separateFolders, Func<FolderStructure, FolderStructure, bool> save)
    {
        _save = save;
        Photos = new FolderStructureEditor(photo, FolderStructure.Branch.Photo, separateFolders, Changed);
        Videos = new FolderStructureEditor(video, FolderStructure.Branch.Video, separateFolders, Changed);
        SeparateFolders = separateFolders;
        SaveCommand = new RelayCommand(Save, () => CanSave);
        _ready = true;
    }

    public FolderStructureEditor Photos { get; }
    public FolderStructureEditor Videos { get; }
    public bool SeparateFolders { get; }

    /// <summary>The Videos tab is shown (else the Photos tab).</summary>
    public bool ShowVideos
    {
        get => _showVideos;
        set
        {
            if (!SetProperty(ref _showVideos, value)) return;
            OnPropertyChanged(nameof(ShowPhotos));
            OnPropertyChanged(nameof(Current));
        }
    }

    public bool ShowPhotos
    {
        get => !ShowVideos;
        set => ShowVideos = !value;
    }

    public FolderStructureEditor Current => ShowVideos ? Videos : Photos;

    /// <summary>In one folder, photos and videos need different Photo / Video folder names.</summary>
    public string? Clash
    {
        get
        {
            if (SeparateFolders) return null;
            var photo = Photos.Structure.Levels.FirstOrDefault(l => l.Kind == FolderLevel.LevelKind.MediaType)?.Photo;
            var video = Videos.Structure.Levels.FirstOrDefault(l => l.Kind == FolderLevel.LevelKind.MediaType)?.Video;
            return photo is not null && video is not null && string.Equals(photo.Trim(), video.Trim(), StringComparison.OrdinalIgnoreCase)
                ? Loc.T("Photos and videos go to the same folder, so their Photo and Video folders need different names.")
                : null;
        }
    }

    public bool CanSave =>
        Photos.Problems.Count == 0 && Videos.Problems.Count == 0 && Clash is null && (Photos.IsChanged || Videos.IsChanged);

    public RelayCommand SaveCommand { get; }

    /// <summary>Raised after a successful save, so the window closes.</summary>
    public event Action? Saved;

    private void Changed()
    {
        // The tabs report their first load while this is being made.
        if (!_ready) return;
        OnPropertyChanged(nameof(Clash));
        OnPropertyChanged(nameof(CanSave));
        SaveCommand.RaiseCanExecuteChanged();
    }

    private void Save()
    {
        if (CanSave && _save(Photos.Structure, Videos.Structure)) Saved?.Invoke();
    }
}

/// <summary>One structure in the editor: the photos' or the videos'.</summary>
public sealed class FolderStructureEditor : ObservableObject
{
    private readonly FolderStructure _original;
    private readonly Action? _changed;
    private bool _cameraFolders;
    private MediaChoice? _selectedMedia;
    private string _yearPrefix = "";
    private string _yearSuffix = "";
    private bool _loading;

    /// <param name="structure">The structure to start from.</param>
    /// <param name="branch">Photos or videos.</param>
    /// <param name="separateFolders">Photos and videos go to different folders: the Photo / Video level is left out.</param>
    /// <param name="changed">Called after every change.</param>
    public FolderStructureEditor(FolderStructure structure, FolderStructure.Branch branch, bool separateFolders, Action? changed = null)
    {
        _original = structure;
        _changed = changed;
        Branch = branch;
        SeparateFolders = separateFolders;
        AddMediaTypeCommand = new RelayCommand(() => Add(FolderLevel.NewMediaTypeLevel()), () => !Has(FolderLevel.LevelKind.MediaType));
        AddMonthCommand = new RelayCommand(() => Add(FolderLevel.NewMonthLevel()), () => !Has(FolderLevel.LevelKind.Month));
        AddFolderCommand = new RelayCommand(() => Add(FolderLevel.NewTextLevel()));
        AddSplitCommand = new RelayCommand(() => Add(FolderLevel.NewSplitLevel()), () => !Has(FolderLevel.LevelKind.Split));
        AddVideoFolderCommand = new RelayCommand(() => AddVideoFolder(""));
        ResetCommand = new RelayCommand(() => Load(StandardStructure), () => !Structure.Equals(StandardStructure));
        Load(structure);
    }

    public FolderStructure.Branch Branch { get; }
    public bool IsPhotos => Branch == FolderStructure.Branch.Photo;
    public bool IsVideos => Branch == FolderStructure.Branch.Video;
    public bool SeparateFolders { get; }
    public string AddMediaTypeLabel => IsPhotos ? Loc.T("+ Photo folder") : Loc.T("+ Video folder");
    public string ResetLabel => IsPhotos ? Loc.T("Reset photos to standard") : Loc.T("Reset videos to standard");
    public string FooterText => IsPhotos
        ? Loc.T("New projects’ photos get this structure. Existing projects keep their folders.")
        : Loc.T("New projects’ videos get this structure. Existing projects keep their folders.");

    /// <summary>"Reset to standard": the standard structure, with folder names in Notch's language.</summary>
    private FolderStructure StandardStructure =>
        SeparateFolders ? FolderStructure.DefaultFor(Loc.Language).WithoutMediaType : FolderStructure.DefaultFor(Loc.Language);

    public ObservableCollection<FolderLevelViewModel> Levels { get; } = [];
    public ObservableCollection<VideoFolderViewModel> VideoFolders { get; } = [];

    /// <summary>The video folders, and "The project folder": where videos and audio go.</summary>
    public ObservableCollection<MediaChoice> MediaChoices { get; } = [];

    public bool CameraFolders
    {
        get => _cameraFolders;
        set
        {
            if (SetProperty(ref _cameraFolders, value)) Changed();
        }
    }

    public MediaChoice? SelectedMedia
    {
        get => _selectedMedia;
        set
        {
            // A picker clears its selection while its list changes; keep the choice.
            if (value is null) return;
            if (SetProperty(ref _selectedMedia, value)) Changed();
        }
    }

    /// <summary>Text before the year in the year folder's name ("Leto" → "Leto 2026").</summary>
    public string YearPrefix
    {
        get => _yearPrefix;
        set
        {
            if (SetProperty(ref _yearPrefix, value ?? "")) Changed();
        }
    }

    /// <summary>Text after the year in the year folder's name ("Projekti" → "2026 Projekti").</summary>
    public string YearSuffix
    {
        get => _yearSuffix;
        set
        {
            if (SetProperty(ref _yearSuffix, value ?? "")) Changed();
        }
    }

    /// <summary>The year folder as it will be named, e.g. "Leto 2026".</summary>
    public string YearExample => Structure.YearFolderName(2026);

    /// <summary>The structure as edited.</summary>
    public FolderStructure Structure => new()
    {
        Levels = Levels.Select(l => l.Level).ToList(),
        CameraFolders = CameraFolders,
        VideoFolders = VideoFolders.Select(f => f.Name).ToList(),
        MediaFolder = SelectedMedia?.Folder?.Name ?? "",
        YearPrefix = _yearPrefix.Trim() is { Length: > 0 } prefix ? prefix : null,
        YearSuffix = _yearSuffix.Trim() is { Length: > 0 } suffix ? suffix : null,
    };

    /// <summary>The structure as new projects get it: without the Photo / Video level when photos and videos go to different folders.</summary>
    private FolderStructure Shown => SeparateFolders ? Structure.WithoutMediaType : Structure;

    /// <summary>Where a sample file goes, its Exported folder, and the same in a multi-day shoot.</summary>
    public IReadOnlyList<FolderExample> Examples
    {
        get
        {
            var shown = Shown;
            var examples = new List<FolderExample> { new(IsPhotos ? Loc.T("A photo") : Loc.T("A video"), string.Join("\\", shown.ExamplePath(Branch))) };
            if (shown.ExampleExports(Branch) is { } exports) examples.Add(new(Loc.T("Exports"), string.Join("\\", exports) + "\\"));
            examples.Add(new(Loc.T("In a multi-day shoot"), string.Join("\\", shown.ExamplePath(Branch, "AMD Koledar 2026"))));
            return examples;
        }
    }

    public IReadOnlyList<string> Problems => Structure.ProblemsFor(Branch);
    public bool HasProblems => Problems.Count > 0;
    public bool IsChanged => !Structure.Equals(_original);

    public ICommand AddMediaTypeCommand { get; }
    public ICommand AddMonthCommand { get; }
    public ICommand AddFolderCommand { get; }
    public ICommand AddSplitCommand { get; }
    public ICommand AddVideoFolderCommand { get; }
    public ICommand ResetCommand { get; }

    // ------------------------------------------------------------------ Editing

    internal void Changed()
    {
        if (_loading) return;
        OnPropertyChanged(nameof(Examples));
        OnPropertyChanged(nameof(YearExample));
        OnPropertyChanged(nameof(Problems));
        OnPropertyChanged(nameof(HasProblems));
        OnPropertyChanged(nameof(IsChanged));
        foreach (var command in new[] { AddMediaTypeCommand, AddMonthCommand, AddSplitCommand, ResetCommand })
        {
            ((RelayCommand)command).RaiseCanExecuteChanged();
        }
        foreach (var level in Levels) level.RefreshCommands();
        _changed?.Invoke();
    }

    internal bool CanMove(FolderLevelViewModel level, int offset)
    {
        var target = Levels.IndexOf(level) + offset;
        return target >= 0 && target < Levels.Count;
    }

    internal void Move(FolderLevelViewModel level, int offset)
    {
        if (!CanMove(level, offset)) return;
        var index = Levels.IndexOf(level);
        Levels.Move(index, index + offset);
        Changed();
    }

    internal void Remove(FolderLevelViewModel level)
    {
        if (!level.CanRemove) return;
        Levels.Remove(level);
        Changed();
    }

    internal void Remove(VideoFolderViewModel folder)
    {
        var choice = MediaChoices.FirstOrDefault(c => c.Folder == folder);
        if (choice is not null && SelectedMedia == choice) SelectedMedia = MediaChoices[^1];
        if (choice is not null) MediaChoices.Remove(choice);
        VideoFolders.Remove(folder);
        Changed();
    }

    private bool Has(FolderLevel.LevelKind kind) => Levels.Any(l => l.Kind == kind);

    /// <summary>New levels go just above the project folder; they can be moved from there.</summary>
    private void Add(FolderLevel level)
    {
        var project = Levels.ToList().FindIndex(l => l.Kind == FolderLevel.LevelKind.Project);
        Levels.Insert(project < 0 ? Levels.Count : project, new FolderLevelViewModel(this, level));
        Changed();
    }

    private VideoFolderViewModel AddVideoFolder(string name)
    {
        var folder = new VideoFolderViewModel(this, name);
        VideoFolders.Add(folder);
        // Before the last choice, "The project folder".
        MediaChoices.Insert(Math.Max(0, MediaChoices.Count - 1), new MediaChoice(folder));
        Changed();
        return folder;
    }

    private void Load(FolderStructure structure)
    {
        _loading = true;
        Levels.Clear();
        foreach (var level in structure.Levels) Levels.Add(new FolderLevelViewModel(this, level));
        CameraFolders = structure.CameraFolders;
        YearPrefix = structure.YearPrefix ?? "";
        YearSuffix = structure.YearSuffix ?? "";
        VideoFolders.Clear();
        MediaChoices.Clear();
        MediaChoices.Add(new MediaChoice(null));
        foreach (var name in structure.VideoFolders) AddVideoFolder(name);
        _selectedMedia = MediaChoices.FirstOrDefault(c =>
            c.Folder is { } folder && structure.MediaFolder.Length > 0 && string.Equals(folder.Name, structure.MediaFolder, StringComparison.OrdinalIgnoreCase))
            ?? MediaChoices[^1];
        _loading = false;
        OnPropertyChanged(nameof(SelectedMedia));
        Changed();
    }
}

/// <summary>One level of the structure in the editor.</summary>
public sealed class FolderLevelViewModel : ObservableObject
{
    private static readonly IReadOnlyList<EnumChoice<FolderLevel.MonthStyles>> s_monthStyles =
    [
        new(FolderLevel.MonthStyles.NumberAndName, Loc.T("11 November")),
        new(FolderLevel.MonthStyles.Number, "11"),
        new(FolderLevel.MonthStyles.Name, Loc.T("November")),
    ];

    private static readonly IReadOnlyList<EnumChoice<FolderLevel.MonthLanguages>> s_monthLanguages =
    [
        new(FolderLevel.MonthLanguages.English, Loc.T("English names")),
        new(FolderLevel.MonthLanguages.Slovenian, Loc.T("Slovenian names")),
    ];

    private static readonly IReadOnlyList<EnumChoice<FolderLevel.DateFormats>> s_dateFormats =
    [
        new(FolderLevel.DateFormats.DayMonthYear, "02.11.2026"),
        new(FolderLevel.DateFormats.YearMonthDay, "2026-11-02"),
        new(FolderLevel.DateFormats.Compact, "20261102"),
    ];

    private static readonly IReadOnlyList<EnumChoice<FolderLevel.NameOrders>> s_nameOrders =
    [
        new(FolderLevel.NameOrders.DateFirst, Loc.T("Date, then name")),
        new(FolderLevel.NameOrders.NameFirst, Loc.T("Name, then date")),
    ];

    private readonly FolderStructureEditor _editor;
    private FolderLevel _level;

    internal FolderLevelViewModel(FolderStructureEditor editor, FolderLevel level)
    {
        _editor = editor;
        _level = level;
        MoveUpCommand = new RelayCommand(() => editor.Move(this, -1), () => editor.CanMove(this, -1));
        MoveDownCommand = new RelayCommand(() => editor.Move(this, 1), () => editor.CanMove(this, 1));
        RemoveCommand = new RelayCommand(() => editor.Remove(this), () => CanRemove);
    }

    public FolderLevel Level => _level;
    public FolderLevel.LevelKind Kind => _level.Kind;

    public string Title => Kind switch
    {
        FolderLevel.LevelKind.MediaType => _editor.IsPhotos ? Loc.T("Photo folder") : Loc.T("Video folder"),
        FolderLevel.LevelKind.Month => Loc.T("Month"),
        FolderLevel.LevelKind.Text => Loc.T("Folder"),
        FolderLevel.LevelKind.Split => Loc.T("Unedited / Exported"),
        _ => Loc.T("Project"),
    };

    public bool IsMediaType => Kind == FolderLevel.LevelKind.MediaType;

    /// <summary>The Photo / Video level shows only this tab's name.</summary>
    public bool ShowsPhotoName => IsMediaType && _editor.IsPhotos;
    public bool ShowsVideoName => IsMediaType && _editor.IsVideos;

    public string MediaTypeNote => _editor.SeparateFolders
        ? Loc.T("Left out: photos and videos go to different folders.")
        : Loc.T("Keeps photos and videos apart in the same folder.");
    public bool IsMonth => Kind == FolderLevel.LevelKind.Month;
    public bool IsText => Kind == FolderLevel.LevelKind.Text;
    public bool IsSplit => Kind == FolderLevel.LevelKind.Split;
    public bool IsProject => Kind == FolderLevel.LevelKind.Project;

    /// <summary>Every structure has a project folder.</summary>
    public bool CanRemove => !IsProject;
    public string RemoveToolTip => CanRemove ? Loc.T("Remove this level") : Loc.T("Every structure has a project folder");

    public string Photo { get => _level.Photo ?? ""; set => Update(_level with { Photo = value }); }
    public string Video { get => _level.Video ?? ""; set => Update(_level with { Video = value }); }
    public string Text { get => _level.Text ?? ""; set => Update(_level with { Text = value }); }
    public string Unedited { get => _level.Unedited ?? ""; set => Update(_level with { Unedited = value }); }
    public string Exported { get => _level.Exported ?? ""; set => Update(_level with { Exported = value }); }

    public FolderLevel.MonthStyles MonthStyle
    {
        get => _level.MonthStyle ?? FolderLevel.MonthStyles.NumberAndName;
        set => Update(_level with { MonthStyle = value });
    }

    public FolderLevel.MonthLanguages MonthLanguage
    {
        get => _level.MonthLanguage ?? FolderLevel.MonthLanguages.English;
        set => Update(_level with { MonthLanguage = value });
    }

    public FolderLevel.DateFormats DateFormat
    {
        get => _level.DateFormat ?? FolderLevel.DateFormats.DayMonthYear;
        set => Update(_level with { DateFormat = value });
    }

    public FolderLevel.NameOrders NameOrder
    {
        get => _level.NameOrder ?? FolderLevel.NameOrders.DateFirst;
        set => Update(_level with { NameOrder = value });
    }

    // Instance properties, so the window's bindings can reach them.
    public IReadOnlyList<EnumChoice<FolderLevel.MonthStyles>> MonthStyleChoices => s_monthStyles;
    public IReadOnlyList<EnumChoice<FolderLevel.MonthLanguages>> MonthLanguageChoices => s_monthLanguages;
    public IReadOnlyList<EnumChoice<FolderLevel.DateFormats>> DateFormatChoices => s_dateFormats;
    public IReadOnlyList<EnumChoice<FolderLevel.NameOrders>> NameOrderChoices => s_nameOrders;

    public ICommand MoveUpCommand { get; }
    public ICommand MoveDownCommand { get; }
    public ICommand RemoveCommand { get; }

    internal void RefreshCommands()
    {
        ((RelayCommand)MoveUpCommand).RaiseCanExecuteChanged();
        ((RelayCommand)MoveDownCommand).RaiseCanExecuteChanged();
    }

    private void Update(FolderLevel level, [CallerMemberName] string? name = null)
    {
        if (level == _level) return;
        _level = level;
        OnPropertyChanged(name);
        _editor.Changed();
    }
}

/// <summary>A folder made in every video project.</summary>
public sealed class VideoFolderViewModel : ObservableObject
{
    private readonly FolderStructureEditor _editor;
    private string _name;

    internal VideoFolderViewModel(FolderStructureEditor editor, string name)
    {
        _editor = editor;
        _name = name;
        RemoveCommand = new RelayCommand(() => editor.Remove(this));
    }

    public string Name
    {
        get => _name;
        set
        {
            if (SetProperty(ref _name, value)) _editor.Changed();
        }
    }

    public ICommand RemoveCommand { get; }
}

/// <summary>Where videos and audio go: a video folder, or the project folder itself (<see cref="Folder"/> is null).</summary>
public sealed class MediaChoice : ObservableObject
{
    public MediaChoice(VideoFolderViewModel? folder)
    {
        Folder = folder;
        if (folder is not null)
        {
            folder.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(VideoFolderViewModel.Name)) OnPropertyChanged(nameof(Title));
            };
        }
    }

    public VideoFolderViewModel? Folder { get; }

    public string Title => Folder switch
    {
        null => Loc.T("The project folder"),
        { Name.Length: 0 } => Loc.T("Untitled folder"),
        var folder => folder.Name,
    };
}
