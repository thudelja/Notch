import Foundation

/// One level of folders below the year folder.
///
/// A flat record with a `kind` and the options that kind uses, so the JSON is the same on the Mac
/// and on Windows (PORTING.md §2).
public struct FolderLevel: Codable, Hashable, Sendable {
    public enum Kind: String, Codable, Sendable, CaseIterable {
        /// "Photo" or "Video", by file type.
        case mediaType
        /// The project's start month.
        case month
        /// A fixed folder name, e.g. "Clients".
        case text
        /// Imports go into `unedited`; an empty `exported` folder with the same path is made beside it.
        case split
        /// The project folder itself: its date and name.
        case project
    }

    public enum MonthStyle: String, Codable, Sendable, CaseIterable {
        /// "11 November"
        case numberAndName
        /// "11"
        case number
        /// "November"
        case name
    }

    public enum MonthLanguage: String, Codable, Sendable, CaseIterable {
        case english
        case slovenian
    }

    public enum DateFormat: String, Codable, Sendable, CaseIterable {
        /// "02.11.2026"
        case dayMonthYear
        /// "2026-11-02"
        case yearMonthDay
        /// "20261102"
        case compact
    }

    public enum NameOrder: String, Codable, Sendable, CaseIterable {
        /// "02.11.2026 Ana Wedding"
        case dateFirst
        /// "Ana Wedding 02.11.2026"
        case nameFirst
    }

    public var kind: Kind
    public var photo: String?
    public var video: String?
    public var monthStyle: MonthStyle?
    public var monthLanguage: MonthLanguage?
    public var text: String?
    public var unedited: String?
    public var exported: String?
    public var dateFormat: DateFormat?
    public var nameOrder: NameOrder?

    public init(kind: Kind) {
        self.kind = kind
    }

    public static func mediaType(photo: String = "Photo", video: String = "Video") -> FolderLevel {
        var level = FolderLevel(kind: .mediaType)
        level.photo = photo
        level.video = video
        return level
    }

    public static func month(style: MonthStyle = .numberAndName, language: MonthLanguage = .english) -> FolderLevel {
        var level = FolderLevel(kind: .month)
        level.monthStyle = style
        level.monthLanguage = language
        return level
    }

    /// A level with a fixed name (kind `text`).
    public static func folder(_ name: String) -> FolderLevel {
        var level = FolderLevel(kind: .text)
        level.text = name
        return level
    }

    public static func split(unedited: String = "Unedited", exported: String = "Exported") -> FolderLevel {
        var level = FolderLevel(kind: .split)
        level.unedited = unedited
        level.exported = exported
        return level
    }

    public static func project(dateFormat: DateFormat = .dayMonthYear, nameOrder: NameOrder = .dateFirst) -> FolderLevel {
        var level = FolderLevel(kind: .project)
        level.dateFormat = dateFormat
        level.nameOrder = nameOrder
        return level
    }

    // New levels in the folder structure editor, with folder names in Notch's language.
    public static func newMediaType() -> FolderLevel { AppLanguage.isSlovenian ? .mediaType(photo: "Foto", video: "Video") : .mediaType() }
    public static func newMonth() -> FolderLevel { .month(language: AppLanguage.isSlovenian ? .slovenian : .english) }
    public static func newFolder() -> FolderLevel { .folder(String(localized: "Folder")) }
    public static func newSplit() -> FolderLevel { AppLanguage.isSlovenian ? .split(unedited: "Neurejeno", exported: "Izvoženo") : .split() }
}

/// The language Notch shows, "en" or "sl": macOS picks it at launch from the app's localizations and the user's
/// preferred languages (or the app's Language setting).
public enum AppLanguage {
    public static let english = "en"
    public static let slovenian = "sl"

    public static var current: String { Bundle.main.preferredLocalizations.first == slovenian ? slovenian : english }
    public static var isSlovenian: Bool { current == slovenian }
}

/// A sample path in the structure editor.
public struct FolderExample: Hashable, Sendable {
    public let title: String
    public let path: String
}

/// How a projects folder lays out its projects, below the year folder (which always comes first, so
/// a year can be moved to another drive as one folder).
///
/// Saved in the projects folder's `.sdbackup/library.json`, so the Mac and Windows versions build the
/// same folders. Each project keeps a copy of the structure it was created with, so changing the
/// structure never moves existing projects.
///
///     standard: 2026/Photo/11 November/02.11.2026 Ana Wedding/R5/IMG_0001.CR3
///               2026/Video/11 November/02.11.2026 Ana Wedding/Media/R5/C0001.MP4
///                                                            /Project  /Assets  /Export
public struct FolderStructure: Codable, Hashable, Sendable {
    public enum Branch: Sendable {
        case photo
        case video
    }

    /// The levels below the year folder, top first. Exactly one is the project folder; only the
    /// Unedited/Exported split may come after it.
    public var levels: [FolderLevel]
    /// A folder per camera for the files (inside the media folder, for videos).
    public var cameraFolders: Bool
    /// Folders made in every video project.
    public var videoFolders: [String]
    /// The one of `videoFolders` that receives videos and audio; "" puts them in the project folder.
    public var mediaFolder: String
    /// Text before the year in the year folder's name ("Leto" → "Leto 2026"), or nil (1.5.2).
    public var yearPrefix: String?
    /// Text after the year in the year folder's name ("Projekti" → "2026 Projekti"), or nil (1.5.2).
    public var yearSuffix: String?

    public init(levels: [FolderLevel], cameraFolders: Bool = true, videoFolders: [String] = ["Media", "Project", "Assets", "Export"], mediaFolder: String = "Media",
                yearPrefix: String? = nil, yearSuffix: String? = nil) {
        self.levels = levels
        self.cameraFolders = cameraFolders
        self.videoFolders = videoFolders
        self.mediaFolder = mediaFolder
        self.yearPrefix = yearPrefix
        self.yearSuffix = yearSuffix
    }

    /// The structure Notch has always used.
    public static let standard = FolderStructure(levels: [.mediaType(), .month(), .project()])

    /// The standard structure with Slovenian folder names: Foto / Video, "11 november", and Posnetki, Projekt, Viri,
    /// Izvoz in video projects.
    public static let standardSlovenian = FolderStructure(
        levels: [.mediaType(photo: "Foto", video: "Video"), .month(language: .slovenian), .project()],
        videoFolders: ["Posnetki", "Projekt", "Viri", "Izvoz"],
        mediaFolder: "Posnetki"
    )

    /// The structure a new, empty projects folder starts with: the standard one, with folder names in `language`.
    /// A folder keeps it (in its library.json) whatever language Notch shows later.
    public static func defaultFor(language: String) -> FolderStructure {
        language == AppLanguage.slovenian ? standardSlovenian : standard
    }

    public var hasSplit: Bool { levels.contains { $0.kind == .split } }

    // MARK: - Folder names

    static let englishMonths = [
        "January", "February", "March", "April", "May", "June",
        "July", "August", "September", "October", "November", "December",
    ]
    static let slovenianMonths = [
        "januar", "februar", "marec", "april", "maj", "junij",
        "julij", "avgust", "september", "oktober", "november", "december",
    ]

    /// "11 November", "11" or "November" (or the Slovenian name).
    public static func monthFolderName(_ day: ShootDay, style: FolderLevel.MonthStyle = .numberAndName, language: FolderLevel.MonthLanguage = .english) -> String {
        let index = min(max(day.month, 1), 12) - 1
        let name = (language == .slovenian ? slovenianMonths : englishMonths)[index]
        switch style {
        case .numberAndName: return "\(ShootDay.twoDigits(day.month)) \(name)"
        case .number: return ShootDay.twoDigits(day.month)
        case .name: return name
        }
    }

    /// The year folder's name: the year, with the text before and after it separated by spaces
    /// ("Leto 2026", "2026 Projekti"), made safe like every folder name.
    public func yearFolderName(_ year: Int) -> String {
        let digits = String(format: "%04d", year)
        let parts = [yearPrefix, digits, yearSuffix]
            .compactMap { $0?.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
        return BackupEngine.sanitizedFolderName(parts.joined(separator: " "), fallback: digits)
    }

    /// The year a folder with this name holds in this structure ("Leto 2026" → 2026), or nil if it isn't a year folder.
    public func year(ofFolder name: String) -> Int? {
        let characters = Array(name)
        guard characters.count >= 4 else { return nil }
        for start in 0...(characters.count - 4) {
            let run = String(characters[start..<start + 4])
            guard run.allSatisfy({ $0.isASCII && $0.isNumber }), let year = Int(run), (1900...2999).contains(year) else { continue }
            if yearFolderName(year).caseInsensitiveCompare(name) == .orderedSame { return year }
        }
        return nil
    }

    /// "02.11.2026 Ana Wedding" with the standard project level; "02.11.2026" for a project named with its date (or not named).
    public static func projectFolderName(name: String, startDay: ShootDay, level: FolderLevel = .project()) -> String {
        let date: String
        switch level.dateFormat ?? .dayMonthYear {
        case .dayMonthYear: date = startDay.folderDate
        case .yearMonthDay: date = "\(startDay.year)-\(ShootDay.twoDigits(startDay.month))-\(ShootDay.twoDigits(startDay.day))"
        case .compact: date = "\(startDay.year)\(ShootDay.twoDigits(startDay.month))\(ShootDay.twoDigits(startDay.day))"
        }
        // A project without a name (1.5.1) is named with its start date: its folder has only the date.
        let safeName = BackupEngine.sanitizedFolderName(name, fallback: "")
        if safeName.isEmpty || safeName == startDay.folderDate { return date }
        return (level.nameOrder ?? .dateFirst) == .nameFirst ? "\(safeName) \(date)" : "\(date) \(safeName)"
    }

    /// This structure's project folder name for a project.
    public func projectFolderName(name: String, startDay: ShootDay) -> String {
        Self.projectFolderName(name: name, startDay: startDay, level: levels.first { $0.kind == .project } ?? .project())
    }

    // MARK: - Paths (components below the projects folder; the same on every OS)

    /// Where a project's files go: for photos the folder holding the camera folders, for videos the
    /// folder holding the video folders. Ends in the Unedited folder when the split comes after the
    /// project folder.
    ///
    /// A multi-day shoot (`series`) has a folder of its own, which takes the month's place (or, in a
    /// structure without months, sits just above the project folder):
    /// - photos: each day's project folder goes in it: 2026/Foto/Unprocessed/AMD Koledar 2026/02.11.2026 Ana;
    /// - videos: the shoot is one video project: its folder holds the video folders (Media, Assets, …)
    ///   for the whole shoot, and each day's folder goes in the media folder (`mediaDayFolder`):
    ///   2026/Video/AMD Koledar 2026, with Media/02.11.2026 Ana/R5 inside.
    public func filesPath(_ branch: Branch, name: String, startDay: ShootDay, series: String? = nil) -> [String] {
        components(branch, name: name, startDay: startDay, series: series, exported: false)
    }

    /// The empty Exported folder for a project, or nil without a split: the same path as the files
    /// down to the project folder, with the Exported name in place of the Unedited one.
    public func exportedPath(_ branch: Branch, name: String, startDay: ShootDay, series: String? = nil) -> [String]? {
        hasSplit ? components(branch, name: name, startDay: startDay, series: series, exported: true) : nil
    }

    /// The path down to and including the project folder (with the Unedited name when the split
    /// is above it).
    public func projectPath(_ branch: Branch, name: String, startDay: ShootDay, series: String? = nil) -> [String] {
        let files = filesPath(branch, name: name, startDay: startDay, series: series)
        return files.count > insideProjectFiles.count ? Array(files.dropLast(insideProjectFiles.count)) : files
    }

    /// The same structure without the Photo / Video level, for photos and videos that go to
    /// different folders (where that level would only add an extra folder).
    public var withoutMediaType: FolderStructure {
        var copy = self
        copy.levels.removeAll { $0.kind == .mediaType }
        return copy
    }

    public var hasMediaType: Bool { levels.contains { $0.kind == .mediaType } }

    /// The split level when it comes after the project folder.
    private var splitInsideProject: FolderLevel? {
        guard let project = levels.firstIndex(where: { $0.kind == .project }) else { return nil }
        return levels[(project + 1)...].first { $0.kind == .split }
    }

    /// The folders between the project folder and its files: the Unedited folder when the split is
    /// inside the project folder, else none. Used for projects in a folder the user chose.
    public var insideProjectFiles: [String] {
        splitInsideProject.map { [Self.safe($0.unedited, fallback: "Unedited")] } ?? []
    }

    /// The empty Exported folder inside the project folder, when the split is inside it.
    public var insideProjectExported: [String]? {
        splitInsideProject.map { [Self.safe($0.exported, fallback: "Exported")] }
    }

    /// For videos of a multi-day shoot: the day's own folder inside the shoot's media folder,
    /// ["02.11.2026 Ana"]; otherwise none.
    public func mediaDayFolder(_ branch: Branch, name: String, startDay: ShootDay, series: String?) -> [String] {
        guard branch == .video, Self.shootFolder(series) != nil else { return [] }
        return [projectFolderName(name: name, startDay: startDay)]
    }

    /// A multi-day shoot's folder name, or nil for no shoot.
    static func shootFolder(_ series: String?) -> String? {
        guard let series, !series.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return nil }
        return safe(series, fallback: "Shoot")
    }

    private func components(_ branch: Branch, name: String, startDay: ShootDay, series: String?, exported: Bool) -> [String] {
        var path = [yearFolderName(startDay.year)]
        var passedSplit = false
        var passedProject = false
        let shoot = Self.shootFolder(series)
        let hasMonth = levels.contains { $0.kind == .month }
        for level in levels {
            switch level.kind {
            case .mediaType:
                path.append(branch == .photo ? Self.safe(level.photo, fallback: "Photo") : Self.safe(level.video, fallback: "Video"))
            case .month:
                // A multi-day shoot's folder takes the month's place.
                path.append(shoot ?? Self.monthFolderName(startDay, style: level.monthStyle ?? .numberAndName, language: level.monthLanguage ?? .english))
            case .text:
                path.append(Self.safe(level.text, fallback: "Folder"))
            case .split:
                path.append(exported ? Self.safe(level.exported, fallback: "Exported") : Self.safe(level.unedited, fallback: "Unedited"))
                passedSplit = true
                // Split inside the project folder: …/Name/Exported
                if exported, passedProject { return path }
            case .project:
                if let shoot, !hasMonth {
                    path.append(shoot)
                }
                // A multi-day shoot's videos share the shoot's folder; each day's folder goes in the media folder.
                if !(branch == .video && shoot != nil) {
                    path.append(Self.projectFolderName(name: name, startDay: startDay, level: level))
                }
                passedProject = true
                // Split above the project folder: …/Exported/…/Name
                if exported, passedSplit { return path }
            }
        }
        return path
    }

    static func safe(_ name: String?, fallback: String) -> String {
        BackupEngine.sanitizedFolderName(name ?? "", fallback: fallback)
    }

    // MARK: - Checking

    /// What is wrong with the structure, in words for the editor; empty when it can be used.
    public var problems: [String] {
        var problems: [String] = []
        let projectIndices = levels.indices.filter { levels[$0].kind == .project }
        if projectIndices.count != 1 {
            problems.append(String(localized: "The structure needs exactly one project folder."))
        }
        if let project = projectIndices.first, levels[(project + 1)...].contains(where: { $0.kind != .split }) {
            problems.append(String(localized: "Only the Unedited / Exported folders can go inside the project folder."))
        }
        let once: [(FolderLevel.Kind, String)] = [
            (.mediaType, String(localized: "Use Photo / Video only once.")),
            (.month, String(localized: "Use the month only once.")),
            (.split, String(localized: "Use Unedited / Exported only once.")),
        ]
        for (kind, problem) in once where levels.filter({ $0.kind == kind }).count > 1 {
            problems.append(problem)
        }
        func blank(_ text: String?) -> Bool { (text ?? "").trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
        func same(_ a: String?, _ b: String?) -> Bool {
            (a ?? "").trimmingCharacters(in: .whitespaces).caseInsensitiveCompare((b ?? "").trimmingCharacters(in: .whitespaces)) == .orderedSame
        }
        for level in levels {
            switch level.kind {
            case .mediaType:
                if blank(level.photo) || blank(level.video) {
                    problems.append(String(localized: "The photo and video folders need names."))
                } else if same(level.photo, level.video) {
                    problems.append(String(localized: "The photo and video folders need different names."))
                }
            case .text:
                if blank(level.text) { problems.append(String(localized: "A folder level has no name.")) }
            case .split:
                if blank(level.unedited) || blank(level.exported) {
                    problems.append(String(localized: "The Unedited and Exported folders need names."))
                } else if same(level.unedited, level.exported) {
                    problems.append(String(localized: "The Unedited and Exported folders need different names."))
                }
            case .month, .project:
                break
            }
        }
        if videoFolders.contains(where: { blank($0) }) {
            problems.append(Self.videoFolderUnnamed)
        }
        let lowered = videoFolders.map { $0.trimmingCharacters(in: .whitespaces).lowercased() }
        if Set(lowered).count != lowered.count {
            problems.append(Self.videoFoldersSameName)
        }
        if !mediaFolder.isEmpty, !videoFolders.contains(where: { same($0, mediaFolder) }) {
            problems.append(Self.mediaFolderMissing)
        }
        return problems
    }

    public var isValid: Bool { problems.isEmpty }

    // Problems with the video project folders, which a photos' structure doesn't use.
    private static var videoFolderUnnamed: String { String(localized: "Every video project folder needs a name.") }
    private static var videoFoldersSameName: String { String(localized: "Video project folders need different names.") }
    private static var mediaFolderMissing: String { String(localized: "The folder for videos must be one of the video project folders.") }

    // MARK: - Describing

    /// The lines Settings shows under the projects folder, with a sample project.
    public var summary: [String] {
        let day = ShootDay(year: 2026, month: 11, day: 2)
        let camera = cameraFolders ? ["Camera"] : []
        var lines = ["Photos: " + Self.arrow(filesPath(.photo, name: "Name", startDay: day) + camera)]
        let media = mediaFolder.isEmpty ? [] : [mediaFolder]
        var videos = "Videos: " + Self.arrow(filesPath(.video, name: "Name", startDay: day) + media + camera)
        let others = videoFolders.filter { $0.caseInsensitiveCompare(mediaFolder) != .orderedSame }
        if !others.isEmpty {
            videos += ", plus " + Self.list(others) + (others.count == 1 ? " folder." : " folders.")
        }
        lines.append(videos)
        if let photoExports = exportedPath(.photo, name: "Name", startDay: day),
           let videoExports = exportedPath(.video, name: "Name", startDay: day) {
            lines.append(photoExports == videoExports
                ? "Exports: " + Self.arrow(photoExports)
                : "Exports: " + Self.arrow(photoExports) + " and " + Self.arrow(videoExports))
        }
        return lines
    }

    /// A sample file's path for photos or videos (2 November 2026, project "Ana Wedding", camera
    /// "R5"), for the editor and Settings: e.g. ["2026", "Photo", "11 November",
    /// "02.11.2026 Ana Wedding", "R5", "IMG_0001.CR3"].
    public func examplePath(_ branch: Branch, series: String? = nil) -> [String] {
        let day = ShootDay(year: 2026, month: 11, day: 2)
        let camera: [String] = cameraFolders ? ["R5"] : []
        switch branch {
        case .photo:
            return filesPath(.photo, name: Self.sampleName, startDay: day, series: series) + camera + ["IMG_0001.CR3"]
        case .video:
            let media: [String] = mediaFolder.isEmpty ? [] : [Self.safe(mediaFolder, fallback: "Media")]
            return filesPath(.video, name: Self.sampleName, startDay: day, series: series) + media
                + mediaDayFolder(.video, name: Self.sampleName, startDay: day, series: series) + camera + ["C0001.MP4"]
        }
    }

    /// The sample project's empty Exported folder for photos or videos, with a split.
    public func exampleExports(_ branch: Branch, series: String? = nil) -> [String]? {
        exportedPath(branch, name: Self.sampleName, startDay: ShootDay(year: 2026, month: 11, day: 2), series: series)
    }

    /// The sample project in the examples.
    private static var sampleName: String { String(localized: "Ana Wedding") }

    /// The problems that matter for one kind of files: a photo structure's video folders are never used.
    public func problems(for branch: Branch) -> [String] {
        guard branch == .photo else { return problems }
        let videoOnly: Set<String> = [Self.videoFolderUnnamed, Self.videoFoldersSameName, Self.mediaFolderMissing]
        return problems.filter { !videoOnly.contains($0) }
    }

    /// Sample paths for the structure editor: where a photo and a video go, and with a split the
    /// empty Exported folders.
    public func examples(separator: String) -> [FolderExample] {
        let day = ShootDay(year: 2026, month: 11, day: 2)
        let name = "Ana Wedding"
        let camera: [String] = cameraFolders ? ["R5"] : []
        let media: [String] = mediaFolder.isEmpty ? [] : [Self.safe(mediaFolder, fallback: "Media")]
        var examples = [
            FolderExample(title: "A photo", path: (filesPath(.photo, name: name, startDay: day) + camera + ["IMG_0001.CR3"]).joined(separator: separator)),
            FolderExample(title: "A video", path: (filesPath(.video, name: name, startDay: day) + media + camera + ["C0001.MP4"]).joined(separator: separator)),
        ]
        if let photo = exportedPath(.photo, name: name, startDay: day), let video = exportedPath(.video, name: name, startDay: day) {
            if photo == video {
                examples.append(FolderExample(title: "Exports", path: photo.joined(separator: separator) + separator))
            } else {
                examples.append(FolderExample(title: "Photo exports", path: photo.joined(separator: separator) + separator))
                examples.append(FolderExample(title: "Video exports", path: video.joined(separator: separator) + separator))
            }
        }
        return examples
    }

    static func arrow(_ components: [String]) -> String {
        components.joined(separator: " › ")
    }

    static func list(_ names: [String]) -> String {
        switch names.count {
        case 0: return ""
        case 1: return names[0]
        default: return names.dropLast().joined(separator: ", ") + " and " + names[names.count - 1]
        }
    }
}
