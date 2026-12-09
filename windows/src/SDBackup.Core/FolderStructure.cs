using System.Text.Json;
using System.Text.Json.Serialization;

namespace SDBackup.Core;

/// <summary>
/// One level of folders below the year folder. A flat record with a <see cref="Kind"/> and the options that kind
/// uses, so the JSON is the same as the Mac version's (PORTING.md §2.1). Unused options stay null and aren't written.
/// </summary>
public sealed record FolderLevel
{
    [JsonConverter(typeof(CamelCaseEnumConverter))]
    public enum LevelKind
    {
        /// <summary>"Photo" or "Video", by file type.</summary>
        MediaType,
        /// <summary>The project's start month.</summary>
        Month,
        /// <summary>A fixed folder name, e.g. "Clients".</summary>
        Text,
        /// <summary>Imports go into Unedited; an empty Exported folder with the same path is made beside it.</summary>
        Split,
        /// <summary>The project folder itself: its date and name.</summary>
        Project,
    }

    /// <summary>"11 November", "11" or "November".</summary>
    [JsonConverter(typeof(CamelCaseEnumConverter))]
    public enum MonthStyles { NumberAndName, Number, Name }

    [JsonConverter(typeof(CamelCaseEnumConverter))]
    public enum MonthLanguages { English, Slovenian }

    /// <summary>"02.11.2026", "2026-11-02" or "20261102".</summary>
    [JsonConverter(typeof(CamelCaseEnumConverter))]
    public enum DateFormats { DayMonthYear, YearMonthDay, Compact }

    /// <summary>"02.11.2026 Ana Wedding" or "Ana Wedding 02.11.2026".</summary>
    [JsonConverter(typeof(CamelCaseEnumConverter))]
    public enum NameOrders { DateFirst, NameFirst }

    // Declared alphabetically, matching the Mac version's sorted JSON keys.
    [JsonPropertyName("dateFormat")] public DateFormats? DateFormat { get; init; }
    [JsonPropertyName("exported")] public string? Exported { get; init; }
    [JsonPropertyName("kind")] public LevelKind Kind { get; init; }
    [JsonPropertyName("monthLanguage")] public MonthLanguages? MonthLanguage { get; init; }
    [JsonPropertyName("monthStyle")] public MonthStyles? MonthStyle { get; init; }
    [JsonPropertyName("nameOrder")] public NameOrders? NameOrder { get; init; }
    [JsonPropertyName("photo")] public string? Photo { get; init; }
    [JsonPropertyName("text")] public string? Text { get; init; }
    [JsonPropertyName("unedited")] public string? Unedited { get; init; }
    [JsonPropertyName("video")] public string? Video { get; init; }

    public static FolderLevel MediaTypeLevel(string photo = "Photo", string video = "Video") =>
        new() { Kind = LevelKind.MediaType, Photo = photo, Video = video };

    public static FolderLevel MonthLevel(MonthStyles style = MonthStyles.NumberAndName, MonthLanguages language = MonthLanguages.English) =>
        new() { Kind = LevelKind.Month, MonthStyle = style, MonthLanguage = language };

    public static FolderLevel TextLevel(string text) => new() { Kind = LevelKind.Text, Text = text };

    public static FolderLevel SplitLevel(string unedited = "Unedited", string exported = "Exported") =>
        new() { Kind = LevelKind.Split, Unedited = unedited, Exported = exported };

    public static FolderLevel ProjectLevel(DateFormats dateFormat = DateFormats.DayMonthYear, NameOrders nameOrder = NameOrders.DateFirst) =>
        new() { Kind = LevelKind.Project, DateFormat = dateFormat, NameOrder = nameOrder };

    // New levels in the folder structure editor, with folder names in Notch's language.
    public static FolderLevel NewMediaTypeLevel() => Loc.IsSlovenian ? MediaTypeLevel("Foto", "Video") : MediaTypeLevel();
    public static FolderLevel NewMonthLevel() => MonthLevel(language: Loc.IsSlovenian ? MonthLanguages.Slovenian : MonthLanguages.English);
    public static FolderLevel NewTextLevel() => TextLevel(Loc.T("Folder"));
    public static FolderLevel NewSplitLevel() => Loc.IsSlovenian ? SplitLevel("Neurejeno", "Izvoženo") : SplitLevel();
}

/// <summary>
/// How a projects folder lays out its projects below the year folder (which always comes first, so a year can be
/// moved to another drive as one folder). Saved in the projects folder's <c>.sdbackup\library.json</c>, so the Mac
/// and Windows versions build the same folders; each project keeps a copy of the structure it was created with, so
/// changing the structure never moves existing projects.
/// <code>
/// standard: 2026\Photo\11 November\02.11.2026 Ana Wedding\R5\IMG_0001.CR3
///           2026\Video\11 November\02.11.2026 Ana Wedding\Media\R5\C0001.MP4  (+ Project, Assets, Export)
/// </code>
/// </summary>
public sealed record FolderStructure
{
    public enum Branch { Photo, Video }

    // Declared alphabetically, matching the Mac version's sorted JSON keys.

    /// <summary>A folder per camera for the files (inside the media folder, for videos).</summary>
    [JsonPropertyName("cameraFolders")] public bool CameraFolders { get; init; } = true;

    /// <summary>The levels below the year folder, top first. Exactly one is the project folder; only the split may follow it.</summary>
    [JsonPropertyName("levels")] public IReadOnlyList<FolderLevel> Levels { get; init; } = [];

    /// <summary>The one of <see cref="VideoFolders"/> that receives videos and audio; "" puts them in the project folder.</summary>
    [JsonPropertyName("mediaFolder")] public string MediaFolder { get; init; } = "Media";

    /// <summary>Folders made in every video project.</summary>
    [JsonPropertyName("videoFolders")] public IReadOnlyList<string> VideoFolders { get; init; } = ["Media", "Project", "Assets", "Export"];

    /// <summary>Text before the year in the year folder's name ("Leto" → "Leto 2026"), or null (1.5.2).</summary>
    [JsonPropertyName("yearPrefix")] public string? YearPrefix { get; init; }

    /// <summary>Text after the year in the year folder's name ("Projekti" → "2026 Projekti"), or null (1.5.2).</summary>
    [JsonPropertyName("yearSuffix")] public string? YearSuffix { get; init; }

    /// <summary>The structure Notch has always used.</summary>
    public static FolderStructure Standard { get; } = new()
    {
        Levels = [FolderLevel.MediaTypeLevel(), FolderLevel.MonthLevel(), FolderLevel.ProjectLevel()],
    };

    /// <summary>
    /// The standard structure with Slovenian folder names: Foto / Video, "11 november", and Posnetki, Projekt, Viri, Izvoz
    /// in video projects.
    /// </summary>
    public static FolderStructure StandardSlovenian { get; } = new()
    {
        Levels = [FolderLevel.MediaTypeLevel("Foto", "Video"), FolderLevel.MonthLevel(language: FolderLevel.MonthLanguages.Slovenian), FolderLevel.ProjectLevel()],
        VideoFolders = ["Posnetki", "Projekt", "Viri", "Izvoz"],
        MediaFolder = "Posnetki",
    };

    /// <summary>
    /// The structure a new, empty projects folder starts with: the standard one, with folder names in
    /// <paramref name="language"/>. A folder keeps it (in its library.json) whatever language Notch shows later.
    /// </summary>
    public static FolderStructure DefaultFor(string language) => language == Loc.Slovenian ? StandardSlovenian : Standard;

    [JsonIgnore] public bool HasSplit => Levels.Any(l => l.Kind == FolderLevel.LevelKind.Split);

    [JsonIgnore] public bool IsStandard => Equals(Standard);

    public bool Equals(FolderStructure? other) =>
        other is not null
        && CameraFolders == other.CameraFolders
        && MediaFolder == other.MediaFolder
        && Levels.SequenceEqual(other.Levels)
        && VideoFolders.SequenceEqual(other.VideoFolders, StringComparer.Ordinal)
        && YearPrefix == other.YearPrefix
        && YearSuffix == other.YearSuffix;

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(CameraFolders);
        hash.Add(MediaFolder);
        foreach (var level in Levels) hash.Add(level);
        foreach (var folder in VideoFolders) hash.Add(folder, StringComparer.Ordinal);
        hash.Add(YearPrefix);
        hash.Add(YearSuffix);
        return hash.ToHashCode();
    }

    // ------------------------------------------------------------------------------------ Folder names

    private static readonly string[] EnglishMonths =
    [
        "January", "February", "March", "April", "May", "June",
        "July", "August", "September", "October", "November", "December",
    ];

    private static readonly string[] SlovenianMonths =
    [
        "januar", "februar", "marec", "april", "maj", "junij",
        "julij", "avgust", "september", "oktober", "november", "december",
    ];

    /// <summary>"11 November", "11" or "November" (or the Slovenian name). The same on every computer, whatever its language.</summary>
    public static string MonthFolderName(ShootDay day,
        FolderLevel.MonthStyles style = FolderLevel.MonthStyles.NumberAndName,
        FolderLevel.MonthLanguages language = FolderLevel.MonthLanguages.English)
    {
        var name = (language == FolderLevel.MonthLanguages.Slovenian ? SlovenianMonths : EnglishMonths)[Math.Clamp(day.Month, 1, 12) - 1];
        return style switch
        {
            FolderLevel.MonthStyles.Number => $"{day.Month:00}",
            FolderLevel.MonthStyles.Name => name,
            _ => $"{day.Month:00} {name}",
        };
    }

    /// <summary>
    /// The year folder's name: the year, with the text before and after it separated by spaces ("Leto 2026",
    /// "2026 Projekti"), made safe like every folder name.
    /// </summary>
    public string YearFolderName(int year)
    {
        var digits = year.ToString("0000", System.Globalization.CultureInfo.InvariantCulture);
        var parts = new[] { YearPrefix?.Trim(), digits, YearSuffix?.Trim() }.Where(part => !string.IsNullOrEmpty(part));
        return NameRules.SanitizedFolderName(string.Join(' ', parts), digits);
    }

    /// <summary>The year a folder with this name holds in this structure ("Leto 2026" → 2026), or null if it isn't a year folder.</summary>
    public int? YearOfFolder(string name)
    {
        for (var i = 0; i + 4 <= name.Length; i++)
        {
            var run = name.AsSpan(i, 4);
            if (!int.TryParse(run, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var year)) continue;
            if (year is >= 1900 and <= 2999 && string.Equals(YearFolderName(year), name, StringComparison.OrdinalIgnoreCase)) return year;
        }
        return null;
    }

    /// <summary>"02.11.2026 Ana Wedding" with the standard project level; "02.11.2026" for a project named with its date (or not named).</summary>
    public static string ProjectFolderName(string name, ShootDay startDay, FolderLevel? level = null)
    {
        level ??= FolderLevel.ProjectLevel();
        var date = level.DateFormat switch
        {
            FolderLevel.DateFormats.YearMonthDay => $"{startDay.Year:0000}-{startDay.Month:00}-{startDay.Day:00}",
            FolderLevel.DateFormats.Compact => $"{startDay.Year:0000}{startDay.Month:00}{startDay.Day:00}",
            _ => startDay.FolderDate,
        };
        // A project without a name (1.5.1) is named with its start date: its folder has only the date.
        var safeName = NameRules.SanitizedFolderName(name, "");
        if (safeName.Length == 0 || safeName == startDay.FolderDate) return date;
        return level.NameOrder == FolderLevel.NameOrders.NameFirst ? $"{safeName} {date}" : $"{date} {safeName}";
    }

    /// <summary>This structure's project folder name for a project.</summary>
    public string ProjectFolderNameFor(string name, ShootDay startDay) =>
        ProjectFolderName(name, startDay, Levels.FirstOrDefault(l => l.Kind == FolderLevel.LevelKind.Project));

    // ------------------------------------------------------- Paths (components below the projects folder)

    /// <summary>
    /// Where a project's files go: for photos the folder holding the camera folders, for videos the folder holding the
    /// video folders. Ends in the Unedited folder when the split comes after the project folder.
    /// <para>
    /// A multi-day shoot (<paramref name="series"/>) has a folder of its own, which takes the month's place (or, in a
    /// structure without months, sits just above the project folder). Photos: each day's project folder goes in it,
    /// 2026\Foto\Unprocessed\AMD Koledar 2026\02.11.2026 Ana. Videos: the shoot is one video project; its folder holds
    /// the video folders (Media, Assets, …) for the whole shoot, and each day's folder goes in the media folder
    /// (<see cref="MediaDayFolder"/>): 2026\Video\AMD Koledar 2026, with Media\02.11.2026 Ana\R5 inside.
    /// </para>
    /// </summary>
    public IReadOnlyList<string> FilesPath(Branch branch, string name, ShootDay startDay, string? series = null) =>
        Components(branch, name, startDay, series, exported: false);

    /// <summary>
    /// The empty Exported folder for a project, or null without a split: the same path as the files down to the project
    /// folder, with the Exported name in place of the Unedited one.
    /// </summary>
    public IReadOnlyList<string>? ExportedPath(Branch branch, string name, ShootDay startDay, string? series = null) =>
        HasSplit ? Components(branch, name, startDay, series, exported: true) : null;

    /// <summary>The path down to and including the project folder (with the Unedited name when the split is above it).</summary>
    public IReadOnlyList<string> ProjectPath(Branch branch, string name, ShootDay startDay, string? series = null)
    {
        var files = FilesPath(branch, name, startDay, series);
        var inside = InsideProjectFiles.Count;
        return files.Count > inside ? files.Take(files.Count - inside).ToList() : files;
    }

    /// <summary>The split level when it comes after the project folder.</summary>
    private FolderLevel? SplitInsideProject
    {
        get
        {
            var project = Levels.ToList().FindIndex(l => l.Kind == FolderLevel.LevelKind.Project);
            return project < 0 ? null : Levels.Skip(project + 1).FirstOrDefault(l => l.Kind == FolderLevel.LevelKind.Split);
        }
    }

    /// <summary>
    /// The folders between the project folder and its files: the Unedited folder when the split is inside the project
    /// folder, else none. Used for projects in a folder the user chose.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string> InsideProjectFiles =>
        SplitInsideProject is { } split ? [Safe(split.Unedited, "Unedited")] : [];

    /// <summary>The empty Exported folder inside the project folder, when the split is inside it.</summary>
    [JsonIgnore]
    public IReadOnlyList<string>? InsideProjectExported =>
        SplitInsideProject is { } split ? [Safe(split.Exported, "Exported")] : null;

    /// <summary>The same structure without the Photo / Video level, for photos and videos that go to different folders.</summary>
    [JsonIgnore]
    public FolderStructure WithoutMediaType => this with { Levels = Levels.Where(l => l.Kind != FolderLevel.LevelKind.MediaType).ToList() };

    [JsonIgnore] public bool HasMediaType => Levels.Any(l => l.Kind == FolderLevel.LevelKind.MediaType);

    /// <summary>For videos of a multi-day shoot: the day's own folder inside the shoot's media folder, ["02.11.2026 Ana"]; otherwise none.</summary>
    public IReadOnlyList<string> MediaDayFolder(Branch branch, string name, ShootDay startDay, string? series) =>
        branch == Branch.Video && ShootFolder(series) is not null ? [ProjectFolderNameFor(name, startDay)] : [];

    /// <summary>A multi-day shoot's folder name, or null for no shoot.</summary>
    internal static string? ShootFolder(string? series) => string.IsNullOrWhiteSpace(series) ? null : Safe(series, "Shoot");

    private List<string> Components(Branch branch, string name, ShootDay startDay, string? series, bool exported)
    {
        var path = new List<string> { YearFolderName(startDay.Year) };
        var passedSplit = false;
        var passedProject = false;
        var shoot = ShootFolder(series);
        var hasMonth = Levels.Any(l => l.Kind == FolderLevel.LevelKind.Month);
        foreach (var level in Levels)
        {
            switch (level.Kind)
            {
                case FolderLevel.LevelKind.MediaType:
                    path.Add(branch == Branch.Photo ? Safe(level.Photo, "Photo") : Safe(level.Video, "Video"));
                    break;
                case FolderLevel.LevelKind.Month:
                    // A multi-day shoot's folder takes the month's place.
                    path.Add(shoot ?? MonthFolderName(startDay, level.MonthStyle ?? FolderLevel.MonthStyles.NumberAndName,
                        level.MonthLanguage ?? FolderLevel.MonthLanguages.English));
                    break;
                case FolderLevel.LevelKind.Text:
                    path.Add(Safe(level.Text, "Folder"));
                    break;
                case FolderLevel.LevelKind.Split:
                    path.Add(exported ? Safe(level.Exported, "Exported") : Safe(level.Unedited, "Unedited"));
                    passedSplit = true;
                    // Split inside the project folder: …\Name\Exported
                    if (exported && passedProject) return path;
                    break;
                case FolderLevel.LevelKind.Project:
                    if (shoot is not null && !hasMonth) path.Add(shoot);
                    // A multi-day shoot's videos share the shoot's folder; each day's folder goes in the media folder.
                    if (!(branch == Branch.Video && shoot is not null)) path.Add(ProjectFolderName(name, startDay, level));
                    passedProject = true;
                    // Split above the project folder: …\Exported\…\Name
                    if (exported && passedSplit) return path;
                    break;
            }
        }
        return path;
    }

    internal static string Safe(string? name, string fallback) => NameRules.SanitizedFolderName(name ?? "", fallback);

    // ------------------------------------------------------------------------------------------ Checking

    /// <summary>What is wrong with the structure, in words for the editor; empty when it can be used.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Problems
    {
        get
        {
            var problems = new List<string>();
            var projectIndices = Levels.Select((level, index) => (level, index))
                .Where(x => x.level.Kind == FolderLevel.LevelKind.Project).Select(x => x.index).ToList();
            if (projectIndices.Count != 1) problems.Add(Loc.T("The structure needs exactly one project folder."));
            if (projectIndices.Count > 0 && Levels.Skip(projectIndices[0] + 1).Any(l => l.Kind != FolderLevel.LevelKind.Split))
            {
                problems.Add(Loc.T("Only the Unedited / Exported folders can go inside the project folder."));
            }
            foreach (var (kind, problem) in new[]
                     {
                         (FolderLevel.LevelKind.MediaType, Loc.T("Use Photo / Video only once.")),
                         (FolderLevel.LevelKind.Month, Loc.T("Use the month only once.")),
                         (FolderLevel.LevelKind.Split, Loc.T("Use Unedited / Exported only once.")),
                     })
            {
                if (Levels.Count(l => l.Kind == kind) > 1) problems.Add(problem);
            }
            foreach (var level in Levels)
            {
                switch (level.Kind)
                {
                    case FolderLevel.LevelKind.MediaType:
                        if (Blank(level.Photo) || Blank(level.Video)) problems.Add(Loc.T("The photo and video folders need names."));
                        else if (Same(level.Photo, level.Video)) problems.Add(Loc.T("The photo and video folders need different names."));
                        break;
                    case FolderLevel.LevelKind.Text:
                        if (Blank(level.Text)) problems.Add(Loc.T("A folder level has no name."));
                        break;
                    case FolderLevel.LevelKind.Split:
                        if (Blank(level.Unedited) || Blank(level.Exported)) problems.Add(Loc.T("The Unedited and Exported folders need names."));
                        else if (Same(level.Unedited, level.Exported)) problems.Add(Loc.T("The Unedited and Exported folders need different names."));
                        break;
                }
            }
            if (VideoFolders.Any(Blank)) problems.Add(VideoFolderUnnamed);
            var lowered = VideoFolders.Select(f => f.Trim().ToLowerInvariant()).ToList();
            if (lowered.Distinct().Count() != lowered.Count) problems.Add(VideoFoldersSameName);
            if (MediaFolder.Length > 0 && !VideoFolders.Any(f => Same(f, MediaFolder)))
            {
                problems.Add(MediaFolderMissing);
            }
            return problems;
        }
    }

    [JsonIgnore] public bool IsValid => Problems.Count == 0;

    // Problems with the video project folders, which a photos' structure doesn't use.
    private static string VideoFolderUnnamed => Loc.T("Every video project folder needs a name.");
    private static string VideoFoldersSameName => Loc.T("Video project folders need different names.");
    private static string MediaFolderMissing => Loc.T("The folder for videos must be one of the video project folders.");

    private static bool Blank(string? text) => string.IsNullOrWhiteSpace(text);

    private static bool Same(string? a, string? b) =>
        string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------------------------------- Describing

    /// <summary>The lines Settings shows under the projects folder, with a sample project.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Summary
    {
        get
        {
            var day = new ShootDay(2026, 11, 2);
            string[] camera = CameraFolders ? ["Camera"] : [];
            var lines = new List<string> { "Photos: " + Arrow([.. FilesPath(Branch.Photo, "Name", day), .. camera]) };
            string[] media = MediaFolder.Length > 0 ? [MediaFolder] : [];
            var videos = "Videos: " + Arrow([.. FilesPath(Branch.Video, "Name", day), .. media, .. camera]);
            var others = VideoFolders.Where(f => !string.Equals(f, MediaFolder, StringComparison.OrdinalIgnoreCase)).ToList();
            if (others.Count > 0) videos += ", plus " + List(others) + (others.Count == 1 ? " folder." : " folders.");
            lines.Add(videos);
            if (ExportedPath(Branch.Photo, "Name", day) is { } photoExports && ExportedPath(Branch.Video, "Name", day) is { } videoExports)
            {
                lines.Add(photoExports.SequenceEqual(videoExports)
                    ? "Exports: " + Arrow(photoExports)
                    : "Exports: " + Arrow(photoExports) + " and " + Arrow(videoExports));
            }
            return lines;
        }
    }

    /// <summary>
    /// A sample file's path for photos or videos (2 November 2026, project "Ana Wedding", camera "R5"), for the editor
    /// and Settings: e.g. ["2026", "Photo", "11 November", "02.11.2026 Ana Wedding", "R5", "IMG_0001.CR3"].
    /// </summary>
    public IReadOnlyList<string> ExamplePath(Branch branch, string? series = null)
    {
        var day = new ShootDay(2026, 11, 2);
        string[] camera = CameraFolders ? ["R5"] : [];
        if (branch == Branch.Photo) return [.. FilesPath(Branch.Photo, SampleName, day, series), .. camera, "IMG_0001.CR3"];
        string[] media = MediaFolder.Length > 0 ? [Safe(MediaFolder, "Media")] : [];
        return [.. FilesPath(Branch.Video, SampleName, day, series), .. media, .. MediaDayFolder(Branch.Video, SampleName, day, series), .. camera, "C0001.MP4"];
    }

    /// <summary>The sample project's empty Exported folder for photos or videos, with a split.</summary>
    public IReadOnlyList<string>? ExampleExports(Branch branch, string? series = null) =>
        ExportedPath(branch, SampleName, new ShootDay(2026, 11, 2), series);

    /// <summary>The sample project in the examples.</summary>
    private static string SampleName => Loc.T("Ana Wedding");

    /// <summary>The problems that matter for one kind of files: a photo structure's video folders are never used.</summary>
    public IReadOnlyList<string> ProblemsFor(Branch branch)
    {
        if (branch != Branch.Photo) return Problems;
        string[] videoOnly = [VideoFolderUnnamed, VideoFoldersSameName, MediaFolderMissing];
        return Problems.Where(p => !videoOnly.Contains(p)).ToList();
    }

    /// <summary>Sample paths for the structure editor: where a photo and a video go, and with a split the empty Exported folders.</summary>
    public IReadOnlyList<FolderExample> Examples(string separator)
    {
        var day = new ShootDay(2026, 11, 2);
        const string name = "Ana Wedding";
        string[] camera = CameraFolders ? ["R5"] : [];
        string[] media = MediaFolder.Length > 0 ? [Safe(MediaFolder, "Media")] : [];
        var examples = new List<FolderExample>
        {
            new("A photo", string.Join(separator, FilesPath(Branch.Photo, name, day).Concat(camera).Append("IMG_0001.CR3"))),
            new("A video", string.Join(separator, FilesPath(Branch.Video, name, day).Concat(media).Concat(camera).Append("C0001.MP4"))),
        };
        if (ExportedPath(Branch.Photo, name, day) is { } photo && ExportedPath(Branch.Video, name, day) is { } video)
        {
            if (photo.SequenceEqual(video))
            {
                examples.Add(new("Exports", string.Join(separator, photo) + separator));
            }
            else
            {
                examples.Add(new("Photo exports", string.Join(separator, photo) + separator));
                examples.Add(new("Video exports", string.Join(separator, video) + separator));
            }
        }
        return examples;
    }

    private static string Arrow(IEnumerable<string> components) => string.Join(" › ", components);

    private static string List(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1],
    };
}

/// <summary>A sample path in the structure editor.</summary>
public sealed record FolderExample(string Title, string Path);

/// <summary>Enum values as camelCase strings ("mediaType"), like the Mac version's raw values.</summary>
public sealed class CamelCaseEnumConverter() : JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false);

/// <summary>
/// Reads a project's video structure without failing the whole file: one this version can't read, or one that breaks
/// the rules, is read as the standard structure (the project stays one made since 1.3, see <see cref="ProjectInfo.VideoStructure"/>).
/// </summary>
public sealed class TolerantVideoStructureConverter : JsonConverter<FolderStructure?>
{
    public override FolderStructure? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind == JsonValueKind.Null) return null;
        try
        {
            return document.RootElement.Deserialize<FolderStructure>(options) is { IsValid: true } structure ? structure : FolderStructure.Standard;
        }
        catch (JsonException)
        {
            return FolderStructure.Standard;
        }
    }

    public override void Write(Utf8JsonWriter writer, FolderStructure? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else JsonSerializer.Serialize(writer, value, options);
    }
}

/// <summary>
/// Reads a folder structure without failing the whole file: one this version can't read (written by a newer version,
/// or damaged) or one that breaks the rules is read as null, meaning the standard structure.
/// </summary>
public sealed class TolerantStructureConverter : JsonConverter<FolderStructure?>
{
    public override bool HandleNull => true;

    public override FolderStructure? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
        try
        {
            var structure = document.RootElement.Deserialize<FolderStructure>(options);
            return structure is { IsValid: true } ? structure : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, FolderStructure? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else JsonSerializer.Serialize(writer, value, options);
    }
}
