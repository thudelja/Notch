import Foundation
import SDBackupCore

/// What the user picked for one shoot day.
enum DayChoice: Hashable {
    case unassigned
    /// A new project, in the photos' and videos' default places or in folders chosen for it.
    case newProject
    /// A new project in an open multi-day shoot: it goes in the shoot's folder.
    case newInShoot(UUID)
    /// A new multi-day shoot, with this day's project as its first.
    case newShoot
    /// A new project in folders picked with Other… (1.4).
    case other
    /// A new project in a remembered Other… folder (1.4).
    case inFolder(UUID)
    /// The same project as the given day: the previous day's, whatever it is, or another day's new project.
    case sameAs(ShootDay)
    case existing(UUID)

    /// A new project of any kind; days can be "same as" it.
    var isNewProject: Bool {
        switch self {
        case .newProject, .newInShoot, .newShoot, .other, .inFolder: return true
        default: return false
        }
    }

    /// In folders picked with Other…, now or before.
    var isOther: Bool {
        switch self {
        case .other, .inFolder: return true
        default: return false
        }
    }
}

struct ChoiceOption: Hashable, Identifiable {
    let choice: DayChoice
    let title: String
    var id: DayChoice { choice }
}

/// A card that has been read and is waiting for the user to say which project each shoot day
/// belongs to.
@MainActor
final class ImportDraft: ObservableObject, Identifiable {
    let id = UUID()
    let volume: VolumeInfo
    let analysis: CardAnalysis
    let days: [DaySummary]
    let recentProjects: [ProjectInfo]
    /// Pinned projects (1.5): offered on every day, above the recent ones.
    @Published var pinnedProjects: [ProjectInfo] {
        didSet { updateTicks() }
    }
    /// Multi-day shoots offered as "New in “…”".
    let openShoots: [MultiDayShoot]
    /// Camera models found on the card, most files first, plus "" for files without camera info.
    let cameraKeys: [String]
    let cameraFileCounts: [String: Int]
    let totalBytes: Int64
    let hasPhotos: Bool
    let hasVideos: Bool

    @Published private(set) var choices: [ShootDay: DayChoice] = [:]
    @Published var projectNames: [ShootDay: String] = [:] {
        didSet { updateTicks() }
    }
    /// The name of a new multi-day shoot started on that day.
    @Published var shootNames: [ShootDay: String] = [:] {
        didSet { updateTicks() }
    }
    /// Ticked days: only these are imported (1.5). Unticked days are offered again next time.
    @Published private(set) var included: Set<ShootDay> = []
    /// Days ready to import as last seen (a project chosen, a name typed for a new one), to tick a day when it becomes ready.
    private var importable: Set<ShootDay> = []
    /// New projects (by the day that makes them) to pin once they're made.
    @Published private(set) var pinNew: Set<ShootDay> = []

    /// The most projects that can be pinned (1.5).
    static let maxPinned = 10
    /// Folders picked with Other… for a day's photos or videos.
    @Published private(set) var photoFolders: [ShootDay: URL] = [:]
    @Published private(set) var videoFolders: [ShootDay: URL] = [:]
    /// Shoots finished in this panel. They still take this import; every day in them shows them as finished.
    @Published var finishedShoots: Set<UUID> = []
    /// Other…: a new "date name" folder in the picked folders (the default), or the files straight in.
    @Published private var newFolders: [ShootDay: Bool] = [:] {
        didSet { updateTicks() }
    }
    /// The choice before Other…, for when its folder picker is closed.
    private var beforeOther: [ShootDay: DayChoice] = [:]
    @Published var cameraNames: [String: String]

    init(
        volume: VolumeInfo, analysis: CardAnalysis, pinnedProjects: [ProjectInfo], recentProjects: [ProjectInfo],
        openShoots: [MultiDayShoot], cameraNames: [String: String]
    ) {
        let days = analysis.days
        let keys = analysis.cameraModels + (analysis.hasUnknownCamera ? [""] : [])
        var counts: [String: Int] = [:]
        for item in analysis.items {
            counts[item.cameraModel ?? "", default: 0] += 1
        }

        self.volume = volume
        self.analysis = analysis
        self.days = days
        self.pinnedProjects = pinnedProjects
        self.recentProjects = recentProjects
        self.openShoots = openShoots
        self.cameraKeys = keys
        self.cameraFileCounts = counts
        self.totalBytes = analysis.totalBytes
        self.cameraNames = cameraNames
        hasPhotos = analysis.items.contains { $0.kind == .photo }
        hasVideos = analysis.items.contains { $0.kind != .photo }

        // Most multi-day cards are one shoot: start with one new project for every day.
        if let first = days.first?.day {
            var initial: [ShootDay: DayChoice] = [:]
            for summary in days {
                initial[summary.day] = summary.day == first ? .newProject : .sameAs(first)
            }
            choices = initial
        }
        // Every day starts unticked, even one that could already be imported.
        importable = readyDays()
    }

    // MARK: - Choices

    func choice(for day: ShootDay) -> DayChoice {
        choices[day] ?? .unassigned
    }

    func setChoice(_ choice: DayChoice, for day: ShootDay) {
        let previous = choices[day]
        choices[day] = choice
        if !choice.isNewProject { pinNew.remove(day) }
        // Choosing a project ticks the day (once it can be imported), even if it was unticked before.
        importable.remove(day)
        if choice == .other, previous != .other {
            // Other… asks for its folders (see `AppModel.chooseOther`); closing goes back to this.
            beforeOther[day] = previous ?? .unassigned
            photoFolders[day] = nil
            videoFolders[day] = nil
        }
        // Days that follow this day ("Same as") need a new answer when it no longer has a project, and, unless it is
        // their previous day, when it is no longer a new project (only new projects are offered for days further away).
        for (other, value) in choices where value == .sameAs(day) {
            if root(of: day) == nil || (!choice.isNewProject && previousDay(of: other) != day) {
                choices[other] = .unassigned
            }
        }
        updateTicks()
    }

    func folder(for branch: FolderStructure.Branch, day: ShootDay) -> URL? {
        // A remembered Other… folder brings its own folders.
        if case .inFolder(let id) = choice(for: day), let remembered = shoot(id)?.folder {
            return (branch == .photo ? remembered.photos : remembered.videos).map { URL(fileURLWithPath: $0, isDirectory: true) }
        }
        return branch == .photo ? photoFolders[day] : videoFolders[day]
    }

    /// Other…'s folders were picked: `photos` for photos and `videos` for videos (nil: their usual place).
    func setOther(photos: URL?, videos: URL?, for day: ShootDay) {
        guard choice(for: day) == .other else { return }
        photoFolders[day] = photos
        videoFolders[day] = videos
        updateTicks()
    }

    /// Other…'s first folder picker was closed: the day goes back to what it was.
    func cancelOther(for day: ShootDay) {
        guard choice(for: day) == .other, photoFolders[day] == nil, videoFolders[day] == nil else { return }
        setChoice(beforeOther[day] ?? .unassigned, for: day)
    }

    /// Other…: a new "date name" folder in the picked folders, or the files straight into them.
    func newFolder(for day: ShootDay) -> Bool {
        if let value = newFolders[day] { return value }
        if case .inFolder(let id) = choice(for: day), let remembered = shoot(id)?.folder { return remembered.newFolder }
        return true
    }

    func setNewFolder(_ value: Bool, for day: ShootDay) {
        newFolders[day] = value
    }

    /// The project's name: typed, or, straight into a picked folder, the folder's name.
    func projectName(for day: ShootDay) -> String {
        let typed = trimmedName(day)
        guard typed.isEmpty, choice(for: day).isOther, !newFolder(for: day) else { return typed }
        return otherFolder(for: day)?.name ?? ""
    }

    /// The Other… folders a day goes to, as they'll be remembered.
    func otherFolder(for day: ShootDay) -> OtherFolder? {
        guard choice(for: day).isOther else { return nil }
        let photos = folder(for: .photo, day: day)?.path
        let videos = folder(for: .video, day: day)?.path
        guard photos != nil || videos != nil else { return nil }
        return OtherFolder(photos: photos, videos: videos, newFolder: newFolder(for: day))
    }

    /// Other… folders this import uses, to remember (or remember again) once it starts.
    var foldersUsed: [OtherFolder] { newProjectsUsed.compactMap { otherFolder(for: $0) } }

    /// The days whose new projects this import makes: the ticked days' own, and those they are "Same as".
    private var newProjectsUsed: [ShootDay] {
        var seen: [ShootDay] = []
        for summary in days where isIncluded(summary.day) {
            if let owner = root(of: summary.day), choice(for: owner).isNewProject, !seen.contains(owner) {
                seen.append(owner)
            }
        }
        return seen
    }

    /// The projects offered on every day: the pinned ones, then the recent ones that aren't pinned.
    private var knownProjects: [ProjectInfo] {
        pinnedProjects + recentProjects.filter { recent in !pinnedProjects.contains { $0.id == recent.id } }
    }

    // MARK: - Pins (1.5)

    func isPinned(_ id: UUID) -> Bool { pinnedProjects.contains { $0.id == id } }

    /// A day's project is pinned: a known project that is, or a new one that will be once it's made.
    func isPinned(day: ShootDay) -> Bool {
        let current = choice(for: day)
        if case .existing(let id) = current { return isPinned(id) }
        return current.isNewProject && pinNew.contains(day)
    }

    /// The pin button is shown for a known project and for a new one (pinned once it's made).
    func showsPin(for day: ShootDay) -> Bool {
        let current = choice(for: day)
        if case .existing = current { return true }
        return current.isNewProject
    }

    /// Room for one more pin, counting the new projects that will be pinned.
    var canPinMore: Bool { pinnedProjects.count + pinNew.count < Self.maxPinned }

    /// Pins or unpins a new day's project once it's made. (A known project is pinned by the app.)
    func toggleNewPin(for day: ShootDay) {
        guard choice(for: day).isNewProject else { return }
        if pinNew.remove(day) == nil, canPinMore { pinNew.insert(day) }
    }

    /// The new projects this import makes that are to be pinned, once `resolvedProjects` has made them.
    func newProjectsToPin(_ projects: [ShootDay: ProjectInfo]) -> [UUID] {
        var ids: [UUID] = []
        for owner in newProjectsUsed where pinNew.contains(owner) {
            let member = days.first { isIncluded($0.day) && root(of: $0.day) == owner && projects[$0.day] != nil }
            if let id = member.flatMap({ projects[$0.day]?.id }), !ids.contains(id) { ids.append(id) }
        }
        return ids
    }

    // MARK: - Ticks (1.5)

    /// The day's tick box is ticked. It can be ticked at any time; Import then says what a ticked day still needs.
    func isTicked(_ day: ShootDay) -> Bool { included.contains(day) }

    /// Ticked and importable: the day is imported.
    func isIncluded(_ day: ShootDay) -> Bool { included.contains(day) && problem(for: day) == nil }

    /// Ticks or unticks a day.
    func setIncluded(_ value: Bool, for day: ShootDay) {
        if value {
            included.insert(day)
        } else {
            included.remove(day)
        }
    }

    /// Days ready to import with nothing left to choose: a project chosen, and a name typed for a new one. (A new
    /// project may go without a name: it is named with its date. Typing a name ticks it all the same.)
    private func readyDays() -> Set<ShootDay> {
        Set(days.map(\.day).filter { day in
            guard problem(for: day) == nil else { return false }
            if let target = root(of: day), choice(for: target).isNewProject, projectName(for: target).isEmpty { return false }
            return true
        })
    }

    /// Ticks every day that has just become ready (a name typed, a project chosen). A ticked day stays ticked until it's unticked.
    private func updateTicks() {
        let ready = readyDays()
        let ticked = included.union(ready.subtracting(importable))
        if ticked != included { included = ticked }
        importable = ready
    }

    func shoot(_ id: UUID) -> MultiDayShoot? {
        openShoots.first { $0.id == id }
    }

    func options(for day: ShootDay) -> [ChoiceOption] {
        var options = [
            // Picks folders for the project anywhere (Other); a day without a project shows it as a hint instead.
            ChoiceOption(choice: .other, title: String(localized: "Choose a project…")),
            ChoiceOption(choice: .newProject, title: String(localized: "New project")),
        ]
        for shoot in openShoots {
            options.append(shoot.folder == nil
                ? ChoiceOption(choice: .newInShoot(shoot.id), title: String(localized: "New in “\(shoot.name)”"))
                : ChoiceOption(choice: .inFolder(shoot.id), title: String(localized: "In “\(shoot.name)”")))
        }
        options.append(ChoiceOption(choice: .newShoot, title: String(localized: "New multi-day shoot…")))
        // The previous day's project, whatever it is (a new or existing project, a shoot, a folder), right after New project.
        let previous = previousDay(of: day)
        if let previous, let target = root(of: previous), target != day {
            options.insert(ChoiceOption(choice: .sameAs(previous), title: previousDayTitle(target)), at: 2)
        }
        for summary in days where summary.day != day && summary.day != previous && choice(for: summary.day).isNewProject {
            options.append(ChoiceOption(choice: .sameAs(summary.day), title: sameAsTitle(summary.day)))
        }
        // Pinned projects first, then the recent ones.
        for project in knownProjects {
            let title = isOnConnectedDrive(project)
                ? "\(project.name) · \(project.startDay.folderDate)"
                : String(localized: "\(project.name) · \(project.startDay.folderDate) (drive not connected)")
            options.append(ChoiceOption(choice: .existing(project.id), title: title))
        }
        return options
    }

    /// The day listed above this one in the panel (the day before it on the card), if any.
    func previousDay(of day: ShootDay) -> ShootDay? {
        guard let index = days.firstIndex(where: { $0.day == day }), index > 0 else { return nil }
        return days[index - 1].day
    }

    /// The day whose choice a day's "Same as" leads to (following "Same as" days), or nil when it leads to no project
    /// (an undecided day, or a loop).
    func root(of day: ShootDay) -> ShootDay? {
        var day = day
        for _ in 0...days.count {
            let current = choice(for: day)
            if case .sameAs(let owner) = current {
                day = owner
                continue
            }
            if current.isNewProject { return day }
            if case .existing = current { return day }
            return nil
        }
        return nil
    }

    /// "Same as the previous day (“Ana”)": the project's name when it has one.
    private func previousDayTitle(_ root: ShootDay) -> String {
        var name = projectName(for: root)
        if case .existing(let id) = choice(for: root) {
            name = knownProjects.first { $0.id == id }?.name ?? ""
        }
        return name.isEmpty
            ? String(localized: "Same as the previous day")
            : String(localized: "Same as the previous day (“\(name)”)")
    }

    /// "Same as “Ana” (new)", or "Same as the new project on 02.11.2026" before it has a name.
    private func sameAsTitle(_ owner: ShootDay) -> String {
        let name = projectName(for: owner)
        return name.isEmpty
            ? String(localized: "Same as the new project on \(owner.folderDate)")
            : String(localized: "Same as “\(name)” (new)")
    }

    private func trimmedName(_ day: ShootDay) -> String {
        (projectNames[day] ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private func trimmedShootName(_ day: ShootDay) -> String {
        (shootNames[day] ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
    }

    // MARK: - Validation

    var isReady: Bool { blockingReason == nil }

    /// Why Import is disabled, if it is: no day is ticked, or a ticked day can't be imported yet (the first one says why).
    var blockingReason: String? {
        let ticked = days.filter { isTicked($0.day) }
        if ticked.isEmpty { return String(localized: "Tick the dates to import.") }
        return ticked.lazy.compactMap { self.problem(for: $0.day) }.first
    }

    /// Why a day can't be imported yet, or nil when it can. A new project without a name is named with its date.
    func problem(for day: ShootDay) -> String? {
        guard let summary = days.first(where: { $0.day == day }) else { return nil }
        switch choice(for: day) {
        case .unassigned:
            return String(localized: "Choose a project for \(day.folderDate).")
        case .other where otherFolder(for: day) == nil:
            return String(localized: "Choose a folder for \(day.folderDate).")
        case .newShoot where trimmedShootName(day).isEmpty:
            return String(localized: "Type a name for the multi-day shoot (\(day.folderDate)).")
        case .newProject, .newInShoot, .newShoot, .other, .inFolder:
            break
        case .sameAs(let owner):
            guard let target = root(of: owner) else {
                return String(localized: "Choose a project for \(owner.folderDate).")
            }
            if case .existing(let id) = choice(for: target) {
                if let project = knownProjects.first(where: { $0.id == id }), !isAvailable(project, for: summary) {
                    return String(localized: "“\(project.name)” is on a drive that isn’t connected. Connect it or choose another project.")
                }
            } else if let targetProblem = problem(for: target) {
                // A day "Same as" a new project can be imported once that project could be (its folders picked, its shoot named).
                return targetProblem
            }
        case .existing(let id):
            if let project = knownProjects.first(where: { $0.id == id }), !isAvailable(project, for: summary) {
                return String(localized: "“\(project.name)” is on a drive that isn’t connected. Connect it or choose another project.")
            }
        }
        return nil
    }

    // MARK: - Result

    /// The project for every ticked day. A new project starts on the earliest ticked day assigned to
    /// it (a ticked day can be "Same as" an unticked one: its project is made all the same); its photos and videos go to their default places (`photosRoot`,
    /// `videosRoot`) or the folders chosen for them, and into its shoot's folder for a multi-day
    /// shoot. Nil when a folder isn't available.
    func resolvedProjects(store: LibraryStore, photosRoot: URL, videosRoot: URL) -> [ShootDay: ProjectInfo]? {
        var result: [ShootDay: ProjectInfo] = [:]
        var newProjectDays: [ShootDay: [ShootDay]] = [:]
        for summary in days where isIncluded(summary.day) {
            switch choice(for: summary.day) {
            case .newProject, .newInShoot, .newShoot, .other, .inFolder:
                newProjectDays[summary.day, default: []].append(summary.day)
            case .sameAs(let owner):
                guard let target = root(of: owner) else { break }
                if case .existing(let id) = choice(for: target) {
                    if let project = store.project(id: id) {
                        result[summary.day] = project
                    }
                } else {
                    newProjectDays[target, default: []].append(summary.day)
                }
            case .existing(let id):
                if let project = store.project(id: id) {
                    result[summary.day] = project
                }
            case .unassigned:
                break
            }
        }
        for (owner, members) in newProjectDays {
            guard let start = members.min(), let shootName = series(for: owner) else { continue }
            // Other… goes to the folders picked for it; other new projects to their default places (a shoot's in its folder).
            let ownerChoice = choice(for: owner)
            let chosen = ownerChoice.isOther
            let newFolder = !ownerChoice.isOther || self.newFolder(for: owner)
            // Without a name, the project is named with its date, and its folder has only the date ("21.11.2026").
            let name = projectName(for: owner)
            guard let project = store.newProject(
                name.isEmpty ? start.folderDate : name, startDay: start, series: shootName.isEmpty ? nil : shootName,
                photos: LibraryStore.Place(root: photosRoot, chosenFolder: chosen ? folder(for: .photo, day: owner) : nil, newFolder: newFolder),
                videos: LibraryStore.Place(root: videosRoot, chosenFolder: chosen ? folder(for: .video, day: owner) : nil, newFolder: newFolder)
            ) else { return nil }
            for day in members {
                result[day] = project
            }
        }
        return result
    }

    /// The shoot name for a day's new project: "" for a plain project, nil when the day doesn't make one.
    private func series(for owner: ShootDay) -> String? {
        switch choice(for: owner) {
        case .newProject, .other, .inFolder: return ""
        case .newInShoot(let id): return shoot(id)?.name ?? ""
        case .newShoot: return trimmedShootName(owner)
        default: return nil
        }
    }

    /// Multi-day shoots this import starts, and those it adds to (by name).
    var shootsUsed: (started: [String], continued: [String]) {
        var started: [String] = []
        var continued: [String] = []
        for owner in newProjectsUsed {
            switch choice(for: owner) {
            case .newShoot: started.append(trimmedShootName(owner))
            case .newInShoot(let id): if let shoot = shoot(id), shoot.folder == nil { continued.append(shoot.name) }
            default: break
            }
        }
        return (started, continued)
    }

    /// Projects moved to an external drive are only available while it is connected.
    private func isOnConnectedDrive(_ project: ProjectInfo) -> Bool {
        Self.exists(project.rootPath) && (!project.hasSeparateVideoFolder || Self.exists(project.videoRoot))
    }

    /// Whether the folders this day's files go to are connected: the photos' and the videos'.
    private func isAvailable(_ project: ProjectInfo, for summary: DaySummary) -> Bool {
        (summary.photos == 0 || Self.exists(project.rootPath))
            && (summary.videos + summary.audio == 0 || Self.exists(project.videoRoot))
    }

    private static func exists(_ path: String) -> Bool {
        !path.isEmpty && FileManager.default.fileExists(atPath: path)
    }

    func cameraName(for item: MediaItem) -> String {
        let name = (cameraNames[item.cameraModel ?? ""] ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        return name.isEmpty ? String(localized: "Camera") : name
    }

    func cameraLabel(_ key: String) -> String {
        key.isEmpty ? String(localized: "No camera info") : key
    }
}
