import AppKit
import SDBackupCore

/// A confirmed import waiting to copy or copying.
struct ImportJob: Identifiable {
    let id = UUID()
    let volume: VolumeInfo
    let plan: ImportPlan
    let projects: [ProjectInfo]
    /// The folder shown in Finder from the history.
    let primaryFolder: URL?

    var title: String {
        switch projects.count {
        case 0: return volume.name
        case 1: return projects[0].name
        default: return String(localized: "\(projects[0].name) + \(projects.count - 1) more")
        }
    }
}

/// Owns the app's state and the import flow:
///
/// 1. A card is inserted → it is read in the background (shoot days, cameras, what's new).
/// 2. The user is notified and picks a project for each shoot day in the menu bar panel.
/// 3. The files are copied into the project folders, verified, and recorded so they are not
///    offered again.
@MainActor
final class AppModel: ObservableObject {
    struct AnalysisProgress: Equatable {
        var done: Int
        var total: Int
    }

    enum CardStatus: Equatable {
        case idle
        case reading
        case needsProject
        case queued
        case importing
    }

    let settings: AppSettings
    let library: LibraryStore
    let log: BackupLog

    @Published private(set) var connectedVolumes: [VolumeInfo] = []
    @Published private(set) var analyzing: VolumeInfo? = nil
    @Published private(set) var analysisProgress: AnalysisProgress? = nil
    @Published private(set) var drafts: [ImportDraft] = []
    @Published private(set) var active: ActiveBackup? = nil
    @Published private(set) var importQueue: [ImportJob] = []
    @Published private(set) var history: [HistoryEntry] = []
    @Published private(set) var migration: ActiveMigration? = nil
    @Published private var analysisQueue: [VolumeInfo] = []
    @Published var launchAtLogin: Bool {
        didSet {
            guard launchAtLogin != LoginItem.isEnabled else { return }
            do {
                try LoginItem.setEnabled(launchAtLogin)
            } catch {
                log.write("Couldn’t change the login item: \(error.localizedDescription)")
                launchAtLogin = LoginItem.isEnabled
            }
        }
    }

    var isBusy: Bool { active != nil || analyzing != nil || migration != nil }

    private let notifier = Notifier()
    private let settingsWindow: SettingsWindowController
    private var observers: [NSObjectProtocol] = []
    private var analysisTask: Task<Void, Never>?
    private var copyTask: Task<Void, Never>?
    private var stopReason: String?
    private var migrationTask: Task<Void, Never>?
    private var migrationStopReason: String?

    private static let historyKey = "importHistory"
    private static let historyLimit = 25
    /// Renamed when the app became Notch (a new app bundle), so the renamed app adds its own login item.
    private static let loginItemConfiguredKey = "loginItemConfigured.notch"

    init() {
        DefaultsMigration.run()
        settings = AppSettings()
        library = LibraryStore()
        log = BackupLog()
        settingsWindow = SettingsWindowController()
        launchAtLogin = LoginItem.isEnabled
        history = Self.loadHistory()

        configureLoginItemOnFirstLaunch()
        notifier.setUp()
        library.library(at: settings.destinationURL)
        // Projects you moved to these folders by hand.
        library.adoptMovedProjects(into: settings.destinationURL, for: .photo)
        if let videos = settings.videosURL { library.adoptMovedProjects(into: videos, for: .video) }
        observeVolumes()
        refreshConnectedVolumes()

        // Cards that were already inserted when the app started.
        if settings.autoBackupEnabled {
            for volume in connectedVolumes {
                prepareImport(volume)
            }
        }

        // Started again from Settings › Language: back to Settings.
        if CommandLine.arguments.contains("--settings") {
            DispatchQueue.main.async { [weak self] in self?.openSettings() }
        }
    }

    // MARK: - Volumes

    func refreshConnectedVolumes() {
        connectedVolumes = VolumeInspector.mountedVolumes().filter { isEligible($0) }
    }

    func status(of volume: VolumeInfo) -> CardStatus {
        if active?.volume.id == volume.id { return .importing }
        if importQueue.contains(where: { $0.volume.id == volume.id }) { return .queued }
        if drafts.contains(where: { $0.volume.id == volume.id }) { return .needsProject }
        if analyzing?.id == volume.id || analysisQueue.contains(where: { $0.id == volume.id }) { return .reading }
        return .idle
    }

    private func isEligible(_ volume: VolumeInfo) -> Bool {
        volume.looksLikeMemoryCard && !destinationIsOn(volume)
    }

    private func destinationIsOn(_ volume: VolumeInfo) -> Bool {
        let destination = settings.destinationURL.standardizedFileURL.path
        let root = volume.url.standardizedFileURL.path
        return destination == root || destination.hasPrefix(root.hasSuffix("/") ? root : root + "/")
    }

    private func observeVolumes() {
        let center = NSWorkspace.shared.notificationCenter
        observers.append(center.addObserver(forName: NSWorkspace.didMountNotification, object: nil, queue: .main) { [weak self] note in
            guard let self, let url = note.userInfo?[NSWorkspace.volumeURLUserInfoKey] as? URL else { return }
            Task { @MainActor in self.volumeDidMount(url) }
        })
        observers.append(center.addObserver(forName: NSWorkspace.willUnmountNotification, object: nil, queue: .main) { [weak self] note in
            guard let self, let url = note.userInfo?[NSWorkspace.volumeURLUserInfoKey] as? URL else { return }
            Task { @MainActor in self.volumeWillUnmount(url) }
        })
        observers.append(center.addObserver(forName: NSWorkspace.didUnmountNotification, object: nil, queue: .main) { [weak self] note in
            guard let self, let url = note.userInfo?[NSWorkspace.volumeURLUserInfoKey] as? URL else { return }
            Task { @MainActor in self.volumeDidUnmount(url) }
        })
    }

    private func volumeDidMount(_ url: URL) {
        library.refreshLocations() // A drive with moved projects may have been connected.
        refreshConnectedVolumes()
        guard settings.autoBackupEnabled,
              let volume = connectedVolumes.first(where: { $0.id == url.path })
        else { return }
        prepareImport(volume)
    }

    /// The user ejected the card in Finder: stop reading or copying so the eject can go through.
    private func volumeWillUnmount(_ url: URL) {
        stopWork(on: url.path, reason: String(localized: "Stopped because the card was ejected. Insert it again to finish the import."))
    }

    private func volumeDidUnmount(_ url: URL) {
        connectedVolumes.removeAll { $0.id == url.path }
        library.refreshLocations()
        stopWork(on: url.path, reason: String(localized: "The card was removed before the import finished. Insert it again to finish."))
        // The notification's path doesn't always match the card's (another spelling of the mount
        // point, or a card that went while being read): look at what's still mounted, and drop the
        // cards, import panels and queued work of the ones that are gone.
        refreshConnectedVolumes()
        dropRemovedCards()
    }

    /// Cards whose mount point is gone take their import panel and queued work with them.
    private func dropRemovedCards() {
        let gone = Set((drafts.map(\.volume) + analysisQueue + importQueue.map(\.volume))
            .filter { !FileManager.default.fileExists(atPath: $0.url.path) }
            .map(\.id))
        for id in gone {
            stopWork(on: id, reason: String(localized: "The card was removed before the import finished. Insert it again to finish."))
        }
    }

    private func stopWork(on volumeID: String, reason: String) {
        analysisQueue.removeAll { $0.id == volumeID }
        importQueue.removeAll { $0.volume.id == volumeID }
        drafts.removeAll { $0.volume.id == volumeID }
        if analyzing?.id == volumeID {
            analysisTask?.cancel()
        }
        if active?.volume.id == volumeID {
            stopReason = stopReason ?? reason
            copyTask?.cancel()
        }
    }

    // MARK: - Step 1: read the card

    /// Reads the card and then asks which project its files belong to. Called automatically when
    /// a card is inserted (if Auto Import is on) and from "Import" in the menu.
    func prepareImport(_ volume: VolumeInfo) {
        guard status(of: volume) == .idle else { return }
        analysisQueue.append(volume)
        startNextAnalysis()
    }

    func cancelAnalysis() {
        analysisTask?.cancel()
    }

    private func startNextAnalysis() {
        guard analyzing == nil else { return }
        while !analysisQueue.isEmpty {
            let volume = analysisQueue.removeFirst()
            if FileManager.default.fileExists(atPath: volume.url.path) {
                analyze(volume)
                return
            }
        }
    }

    private func analyze(_ volume: VolumeInfo) {
        analyzing = volume
        analysisProgress = nil
        let ledger = library.ledger(forCard: volume.cardID)
        let source = volume.url
        let volumeID = volume.id

        analysisTask = Task.detached(priority: .userInitiated) { [self] in
            let outcome: Result<CardAnalysis, Error>
            do {
                let analysis = try await CardAnalyzer().analyze(
                    source: source,
                    isAlreadyImported: { ledger.contains($0) },
                    progress: { done, total in
                        guard done % 20 == 0 || done == total else { return }
                        Task { @MainActor in self.updateAnalysisProgress(done: done, total: total, volumeID: volumeID) }
                    }
                )
                outcome = .success(analysis)
            } catch {
                outcome = .failure(error)
            }
            await self.analysisFinished(volume, outcome: outcome)
        }
    }

    private func updateAnalysisProgress(done: Int, total: Int, volumeID: String) {
        guard analyzing?.id == volumeID else { return }
        analysisProgress = AnalysisProgress(done: done, total: total)
    }

    private func analysisFinished(_ volume: VolumeInfo, outcome: Result<CardAnalysis, Error>) {
        guard analyzing?.id == volume.id else { return }
        analyzing = nil
        analysisProgress = nil
        analysisTask = nil

        switch outcome {
        case .success(let analysis) where analysis.isEmpty:
            let detail = analysis.alreadyImported > 0
                ? Plural.text(analysis.alreadyImported, "The {0:N0} file on it was imported before.", "All {0:N0} files on it were imported before.")
                : String(localized: "It has no photos, videos or audio.")
            log.write("“\(volume.name)”: nothing new. \(detail)")
            notify(String(localized: "Nothing new on “\(volume.name)”"), detail)
            if settings.ejectWhenDone, analysis.alreadyImported > 0 {
                eject(volume, announce: true)
            }
        case .success where !FileManager.default.fileExists(atPath: volume.url.path):
            // Ejected just as the reading finished: no import panel for a card that's gone.
            log.write("“\(volume.name)” was removed while it was being read.")
        case .success(let analysis):
            let draft = makeDraft(for: volume, analysis: analysis)
            drafts.append(draft)
            log.write("Read “\(volume.name)”: \(analysis.items.count) new files on \(draft.days.count) shoot day(s), \(analysis.alreadyImported) imported before")
            notify(
                String(localized: "“\(volume.name)” is ready to import"),
                String(localized: "\(Format.count(draft.days.count, "shoot day")), \(Format.count(analysis.items.count, "new file")). Click the SD card icon in the menu bar to choose the project.")
            )
        case .failure(let error):
            guard !(error is CancellationError) else { break }
            let message = error.localizedDescription
            log.write("Couldn’t read “\(volume.name)”: \(message)")
            record(.failed, title: volume.name, volume: volume, result: nil, folder: nil, message: message)
            notify(String(localized: "Couldn’t read “\(volume.name)”"), message)
        }
        startNextAnalysis()
    }

    private func makeDraft(for volume: VolumeInfo, analysis: CardAnalysis) -> ImportDraft {
        library.refreshLocations()
        var names: [String: String] = [:]
        for model in analysis.cameraModels {
            names[model] = library.cameraName(forModel: model, make: analysis.make(forModel: model))
        }
        if analysis.hasUnknownCamera {
            names[""] = library.cameraName(forCard: volume.cardID)
                ?? (analysis.cameraModels.count == 1 ? names[analysis.cameraModels[0]] : nil)
                ?? String(localized: "Camera")
        }
        return ImportDraft(
            volume: volume,
            analysis: analysis,
            pinnedProjects: pinnedProjects,
            recentProjects: library.recentProjects(limit: 2),
            openShoots: library.shoots.open,
            cameraNames: names
        )
    }

    // MARK: - Step 2: the user picks projects

    /// "Not Now": forget the answers; the card can be imported later from the menu.
    func dismiss(_ draft: ImportDraft) {
        drafts.removeAll { $0.id == draft.id }
    }

    func startImport(_ draft: ImportDraft) {
        guard draft.isReady else { return }
        library.refreshLocations()
        guard let projects = draft.resolvedProjects(
            store: library, photosRoot: settings.destinationURL, videosRoot: settings.videosURL ?? settings.destinationURL
        ) else {
            let folders = settings.abbreviatedVideos.map { String(localized: "\(settings.abbreviatedDestination) or \($0)") } ?? settings.abbreviatedDestination
            showAlert(
                String(localized: "The projects folder isn’t available"),
                String(localized: "\(folders) can’t be used. If it’s on an external drive, connect it, or choose another folder in Settings.")
            )
            return
        }
        // Each file needs its folder's drive: the photos' or the videos'.
        let offline = draft.analysis.items.lazy.compactMap { item -> ProjectInfo? in
            guard let project = projects[item.day] else { return nil }
            return (item.kind == .photo ? project.rootPath : project.videoRoot).isEmpty ? project : nil
        }.first
        if let offline {
            showAlert(String(localized: "Connect the drive"), String(localized: "“\(offline.name)” is on a drive that isn’t connected. Connect it and click Import again."))
            return
        }
        let plan = ProjectLayout.plan(items: draft.analysis.items, projects: projects) { draft.cameraName(for: $0) }
        library.rememberCameraNames(draft.cameraNames, cardID: draft.volume.cardID)
        let shoots = draft.shootsUsed
        for name in shoots.started { library.shoots.start(name) }
        for name in shoots.continued { library.shoots.markUsed(name) }
        for folder in draft.foldersUsed { library.shoots.remember(folder) }
        pin(draft.newProjectsToPin(projects))
        drafts.removeAll { $0.id == draft.id }
        guard !plan.items.isEmpty else { return }

        let used = Array(Set(projects.values)).sorted { $0.startDay < $1.startDay }
        var primaryFolder: URL?
        if let first = used.first {
            let hasPhotos = draft.analysis.items.contains { $0.kind == .photo && projects[$0.day]?.id == first.id }
            primaryFolder = hasPhotos ? ProjectLayout.photoFolder(for: first) : ProjectLayout.videoFolder(for: first)
        }

        importQueue.append(ImportJob(volume: draft.volume, plan: plan, projects: used, primaryFolder: primaryFolder))
        startNextImport()
    }

    // MARK: - Pinned projects (1.5)

    /// The pinned projects Notch knows, most recently pinned first. (A new project is known once it's imported.)
    var pinnedProjects: [ProjectInfo] {
        settings.pinnedProjects.compactMap { library.project(id: $0) }
    }

    func isPinned(_ id: UUID) -> Bool { settings.pinnedProjects.contains(id) }

    /// Pins or unpins a known project from the import panel.
    func togglePin(_ id: UUID) {
        if isPinned(id) { unpin([id]) } else { pin([id]) }
    }

    /// Pins projects, as many as there is room for (up to `ImportDraft.maxPinned`).
    func pin(_ ids: [UUID]) {
        let room = max(0, ImportDraft.maxPinned - pinnedProjects.count)
        let adding = Array(ids.filter { !isPinned($0) }.prefix(room))
        guard !adding.isEmpty else { return }
        settings.pinnedProjects = adding + settings.pinnedProjects
        pinsChanged()
    }

    func unpin(_ ids: [UUID]) {
        settings.pinnedProjects.removeAll { ids.contains($0) }
        pinsChanged()
    }

    /// Open import panels offer the new pins. (Recent reads them from the settings.)
    private func pinsChanged() {
        let pinned = pinnedProjects
        for draft in drafts { draft.pinnedProjects = pinned }
    }

    /// Recent › pin: the import's projects, pinned or unpinned together. Nil for entries without known projects.
    func pinnableProjects(_ entry: HistoryEntry) -> [UUID]? {
        guard entry.kind != .migration, let ids = entry.projectIDs, !ids.isEmpty,
              ids.allSatisfy({ library.project(id: $0) != nil }) else { return nil }
        return ids
    }

    /// Whether Recent's pin can pin these projects: they fit, or they're all pinned already (to unpin).
    func canPin(_ ids: [UUID]) -> Bool {
        ids.allSatisfy(isPinned) || pinnedProjects.count + ids.filter({ !isPinned($0) }).count <= ImportDraft.maxPinned
    }

    func togglePins(_ ids: [UUID]) {
        if ids.allSatisfy(isPinned) { unpin(ids) } else { pin(ids) }
    }

    // MARK: - Step 3: copy

    func cancelImport() {
        stopReason = String(localized: "Cancelled. Files copied so far were kept.")
        copyTask?.cancel()
    }

    private func startNextImport() {
        // Imports wait while a year is being moved, in case they belong to that year.
        while active == nil, migration == nil, !importQueue.isEmpty {
            let job = importQueue.removeFirst()
            if FileManager.default.fileExists(atPath: job.volume.url.path) {
                run(job)
            } else {
                notify(String(localized: "Couldn’t import “\(job.volume.name)”"), String(localized: "The card was removed. Insert it again to import."))
            }
        }
    }

    private func run(_ job: ImportJob) {
        let backup = ActiveBackup(volume: job.volume, title: job.title)
        let backupID = backup.id
        // Projects that were moved to another drive are imported there. If that drive isn't
        // connected, the copy stops straight away with "connect the drive".
        let roots = Set(job.projects.map(\.rootPath))
        let destination = roots.count == 1
            ? URL(fileURLWithPath: roots.first!, isDirectory: true)
            : settings.destinationURL

        active = backup
        stopReason = nil
        log.write("Importing “\(job.volume.name)” into \(job.title): \(Format.count(job.plan.fileCount, "file")), \(Format.bytes(job.plan.byteCount))")

        copyTask = Task.detached(priority: .userInitiated) { [self] in
            let activity = ProcessInfo.processInfo.beginActivity(
                options: [.userInitiated, .idleSystemSleepDisabled],
                reason: "Importing an SD card"
            )
            defer { ProcessInfo.processInfo.endActivity(activity) }

            let outcome: Result<BackupResult, Error>
            do {
                let result = try BackupEngine().copy(
                    job.plan.items,
                    from: job.volume.url,
                    to: destination,
                    createFolders: job.plan.foldersToCreate,
                    progress: { progress in
                        Task { @MainActor in self.update(progress, backupID: backupID) }
                    }
                )
                outcome = .success(result)
            } catch {
                outcome = .failure(error)
            }
            await self.importFinished(job, backupID: backupID, outcome: outcome)
        }
    }

    private func update(_ progress: BackupProgress, backupID: UUID) {
        guard var backup = active, backup.id == backupID else { return }
        if progress.phase == .copying, backup.copyStartedAt == nil {
            backup.copyStartedAt = Date()
        }
        backup.progress = progress
        active = backup
    }

    private func importFinished(_ job: ImportJob, backupID: UUID, outcome: Result<BackupResult, Error>) {
        guard active?.id == backupID else { return }
        active = nil
        copyTask = nil

        switch outcome {
        case .success(let result):
            var ledger = library.ledger(forCard: job.volume.cardID)
            for file in result.processedFiles {
                ledger.record(file.source, destination: file.destination)
            }
            library.saveLedger(ledger, forCard: job.volume.cardID)
            library.markUsed(job.projects)
            // A new project pinned in the panel is known now: open panels offer it.
            if job.projects.contains(where: { isPinned($0.id) }) { pinsChanged() }
            importSucceeded(job, result: result)
        case .failure(let error):
            importFailed(job, error: error)
        }
        stopReason = nil
        startNextImport()
    }

    private func importSucceeded(_ job: ImportJob, result: BackupResult) {
        let copied = "\(Format.count(result.filesCopied, "file")) (\(Format.bytes(result.bytesCopied)))"
        var lines = [
            "Imported “\(job.volume.name)” into \(job.title): \(copied) copied, "
                + "\(result.filesAlreadyBackedUp) already there, \(result.failures.count) failed",
        ]
        lines += job.projects.map { "    \($0.name): \(ProjectLayout.photoFolder(for: $0).path) | \(ProjectLayout.videoFolder(for: $0).path)" }
        lines += result.failures.prefix(500).map { "    FAILED \($0.relativePath): \($0.message)" }
        log.write(lines)
        handOffPhotos(result)

        if result.isComplete {
            record(.completed, title: job.title, volume: job.volume, result: result, folder: job.primaryFolder, projects: job.projects)
            notify(String(localized: "Import complete"), String(localized: "Copied \(copied) from “\(job.volume.name)” into \(job.title)."))
            let moreForThisCard = importQueue.contains { $0.volume.id == job.volume.id }
                || drafts.contains { $0.volume.id == job.volume.id }
            if settings.ejectWhenDone, !moreForThisCard {
                eject(job.volume, announce: true)
            }
        } else {
            record(.completedWithErrors, title: job.title, volume: job.volume, result: result, folder: job.primaryFolder, projects: job.projects)
            notify(
                String(localized: "Import finished with problems"),
                Plural.text(
                    result.failures.count,
                    "Copied {1} into {2}, but {0:N0} file couldn’t be copied. Open the log for details.",
                    "Copied {1} into {2}, but {0:N0} files couldn’t be copied. Open the log for details.",
                    copied, job.title
                )
            )
        }
    }

    /// Opens the folders that received new photos in the app chosen in Settings, which then shows
    /// its own import window. Never affects the import itself.
    private func handOffPhotos(_ result: BackupResult) {
        let app = settings.photoApp
        let folders = PhotoHandoff.folders(from: result)
        guard app != .none, !folders.isEmpty else { return }
        let photos = Format.count(PhotoHandoff.photoCount(in: result), "new photo")
        Task { @MainActor in
            switch await PhotoAppLauncher.open(folders, in: app) {
            case .opened:
                log.write("Opened \(photos) in \(app.title): " + folders.map(\.path).joined(separator: ", "))
            case .notInstalled:
                log.write("\(app.title) isn’t installed, so the \(photos) weren’t opened in it.")
                notify(
                    String(localized: "\(app.title) not found"),
                    String(localized: "Notch couldn’t find \(app.title) on this Mac, so the new photos weren’t opened in it. You can choose another app in Settings.")
                )
            case .failed(let message):
                log.write("Couldn’t open the \(photos) in \(app.title): \(message)")
            }
        }
    }

    private func importFailed(_ job: ImportJob, error: Error) {
        let outcome: HistoryEntry.Outcome
        let message: String
        if error is CancellationError {
            outcome = .cancelled
            message = stopReason ?? String(localized: "Cancelled. Files copied so far were kept.")
        } else if (error as? BackupError) == .sourceDisappeared {
            outcome = .failed
            message = String(localized: "The card was removed before the import finished. Insert it again to finish.")
        } else {
            outcome = .failed
            message = error.localizedDescription
        }

        log.write("Import of “\(job.volume.name)” into \(job.title) stopped: \(message)")
        record(outcome, title: job.title, volume: job.volume, result: nil, folder: job.primaryFolder, message: message)
        notify(outcome == .cancelled ? String(localized: "Import stopped") : String(localized: "Import failed"), message)
    }

    // MARK: - History

    private func record(
        _ outcome: HistoryEntry.Outcome,
        title: String,
        volume: VolumeInfo,
        result: BackupResult?,
        folder: URL?,
        message: String? = nil,
        projects: [ProjectInfo] = []
    ) {
        var entry = HistoryEntry(
            title: title,
            cardName: volume.name,
            cardID: volume.cardID,
            date: Date(),
            outcome: outcome,
            filesCopied: result?.filesCopied ?? 0,
            bytesCopied: result?.bytesCopied ?? 0,
            filesAlreadyBackedUp: result?.filesAlreadyBackedUp ?? 0,
            failedFiles: result?.failures.count ?? 0,
            message: message,
            folderPath: folder?.path,
            kind: .cardImport
        )
        entry.projectIDs = projects.isEmpty ? nil : projects.map(\.id)
        appendHistory(entry)
    }

    private func appendHistory(_ entry: HistoryEntry) {
        history.insert(entry, at: 0)
        if history.count > Self.historyLimit {
            history.removeLast(history.count - Self.historyLimit)
        }
        if let data = try? JSONEncoder().encode(history) {
            UserDefaults.standard.set(data, forKey: Self.historyKey)
        }
    }

    private static func loadHistory() -> [HistoryEntry] {
        guard let data = UserDefaults.standard.data(forKey: historyKey),
              let entries = try? JSONDecoder().decode([HistoryEntry].self, from: data)
        else { return [] }
        return entries
    }

    /// The most recent successful import from this card.
    func lastImport(of volume: VolumeInfo) -> HistoryEntry? {
        history.first { entry in
            entry.cardID == volume.cardID && (entry.outcome == .completed || entry.outcome == .completedWithErrors)
        }
    }

    func clearHistory() {
        history = []
        UserDefaults.standard.removeObject(forKey: Self.historyKey)
    }

    // MARK: - Actions

    func eject(_ volume: VolumeInfo, announce: Bool = false) {
        Task { @MainActor in
            // Spotlight or Finder can briefly keep a freshly used card busy, so retry a few times.
            for attempt in 1...3 {
                do {
                    try NSWorkspace.shared.unmountAndEjectDevice(at: volume.url)
                    if announce {
                        self.notify(String(localized: "“\(volume.name)” ejected"), String(localized: "It’s safe to remove the card."))
                    }
                    return
                } catch {
                    if attempt == 3 {
                        self.notify(String(localized: "Couldn’t eject “\(volume.name)”"), error.localizedDescription)
                        return
                    }
                    try? await Task.sleep(nanoseconds: 2_000_000_000)
                }
            }
        }
    }

    func revealDestination() {
        let url = settings.destinationURL
        _ = NSWorkspace.shared.open(FileManager.default.fileExists(atPath: url.path) ? url : url.deletingLastPathComponent())
    }

    func reveal(_ entry: HistoryEntry) {
        if let path = entry.folderPath, FileManager.default.fileExists(atPath: path) {
            NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: path, isDirectory: true)])
        } else {
            revealDestination()
        }
    }

    func openLog() {
        if !FileManager.default.fileExists(atPath: log.url.path) {
            try? Data().write(to: log.url)
        }
        _ = NSWorkspace.shared.open(log.url)
    }

    func openSettings() {
        settingsWindow.show(model: self)
    }

    func chooseDestination() {
        let panel = NSOpenPanel()
        panel.title = String(localized: "Choose Projects Folder")
        panel.message = String(localized: "Year folders (2026, 2027, …) with your projects inside are created here.")
        panel.prompt = String(localized: "Choose")
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.canCreateDirectories = true
        panel.allowsMultipleSelection = false
        panel.directoryURL = settings.destinationURL
        AppActivation.bringToFront()
        guard panel.runModal() == .OK, let url = panel.url else { return }
        let projects = library.useProjectsFolder(url, for: .photo)
        settings.destinationPath = projects.path
        refreshConnectedVolumes()
        explainYearFolder(picked: url, used: projects)
    }

    /// A year folder was picked as a projects folder: says that the folder it is in is used.
    private func explainYearFolder(picked: URL, used: URL) {
        guard picked.standardizedFileURL.path != used.standardizedFileURL.path else { return }
        let name = picked.lastPathComponent
        let place = (used.path as NSString).abbreviatingWithTildeInPath
        let alert = NSAlert()
        alert.messageText = String(localized: "“\(name)” is a year folder")
        alert.informativeText = String(localized: "Notch makes the year folders itself, so it uses the folder that “\(name)” is in: \(place)")
        AppActivation.bringToFront()
        alert.runModal()
    }

    /// Settings › Videos: a separate projects folder for videos. New projects put their videos there.
    func chooseVideosFolder() {
        let panel = NSOpenPanel()
        panel.title = String(localized: "Choose a Folder for Videos")
        panel.message = String(localized: "Videos of new projects go here, with their own folder structure.")
        panel.prompt = String(localized: "Choose")
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.canCreateDirectories = true
        panel.allowsMultipleSelection = false
        panel.directoryURL = settings.videosURL ?? settings.destinationURL
        AppActivation.bringToFront()
        guard panel.runModal() == .OK, let url = panel.url else { return }
        let videos = library.useProjectsFolder(url, for: .video)
        settings.videosPath = videos.standardizedFileURL.path == settings.destinationURL.standardizedFileURL.path ? "" : videos.path
        explainYearFolder(picked: url, used: videos)
    }

    /// Settings › Videos › Same as Photos.
    func keepVideosWithPhotos() {
        settings.videosPath = ""
    }

    /// Import panel › Other…: asks for the folder this day's photos go in, then, if the card has
    /// videos, the videos' folder (cancelling that one leaves them in their usual place). Your
    /// settings don't change.
    func chooseOther(for day: ShootDay, in draft: ImportDraft) {
        var photos: URL?
        if draft.hasPhotos {
            photos = pickFolder(
                title: String(localized: "Where Should the Photos Go?"),
                message: String(localized: "Choose the folder for the photos of \(day.folderDate). Notch makes the project’s folder (date and name) in it, or puts them straight in."),
                start: settings.destinationURL
            )
            guard photos != nil else {
                draft.cancelOther(for: day)
                return
            }
        }
        var videos: URL?
        if draft.hasVideos {
            videos = pickFolder(
                title: String(localized: "Where Should the Videos Go?"),
                message: draft.hasPhotos
                    ? String(localized: "Choose the folder for the videos, or click Cancel to keep them in their usual place.")
                    : String(localized: "Choose the folder for the videos of \(day.folderDate). Notch makes the project’s folder (date and name) in it, or puts them straight in."),
                start: photos ?? settings.videosURL ?? settings.destinationURL
            )
            if videos == nil, !draft.hasPhotos {
                draft.cancelOther(for: day)
                return
            }
        }
        draft.setOther(photos: photos?.standardizedFileURL, videos: videos?.standardizedFileURL, for: day)
    }

    private func pickFolder(title: String, message: String, start: URL) -> URL? {
        let panel = NSOpenPanel()
        panel.title = title
        panel.message = message
        panel.prompt = String(localized: "Choose")
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.canCreateDirectories = true
        panel.allowsMultipleSelection = false
        panel.directoryURL = start
        AppActivation.bringToFront()
        return panel.runModal() == .OK ? panel.url : nil
    }

    /// The import panel's or Settings' "hold to finish": the shoot leaves the import panel.
    func finishShoot(_ id: UUID) {
        guard let shoot = library.shoots.shoot(id: id) else { return }
        library.shoots.finish(id)
        log.write("Finished the multi-day shoot “\(shoot.name)”")
    }

    func reopenShoot(_ id: UUID) {
        library.shoots.reopen(id)
    }

    func forgetImportedFiles() {
        let alert = NSAlert()
        alert.messageText = String(localized: "Forget which files were imported?")
        alert.informativeText = String(localized: "Every file on every card will be offered for import again. Files that are already in a project folder are still skipped when you pick the same project.")
        alert.addButton(withTitle: String(localized: "Cancel"))
        alert.addButton(withTitle: String(localized: "Forget"))
        AppActivation.bringToFront()
        guard alert.runModal() == .alertSecondButtonReturn else { return }
        library.forgetImports()
    }

    func forgetCameraNames() {
        library.forgetCameraNames()
    }

    func quit() {
        guard confirmLeaving(restart: false) else { return }
        NSApp.terminate(nil)
    }

    /// Settings › Language: starts Notch again (with Settings open), in the chosen language.
    func restart() {
        guard confirmLeaving(restart: true) else { return }
        let configuration = NSWorkspace.OpenConfiguration()
        configuration.createsNewApplicationInstance = true
        configuration.arguments = ["--settings"]
        NSWorkspace.shared.openApplication(at: Bundle.main.bundleURL, configuration: configuration) { _, _ in
            DispatchQueue.main.async { NSApp.terminate(nil) }
        }
    }

    /// Asks first while a card is being read or imported or a year moved, and stops that work.
    private func confirmLeaving(restart: Bool) -> Bool {
        guard isBusy else { return true }
        let alert = NSAlert()
        if migration != nil {
            alert.messageText = String(localized: "A year is being moved")
            alert.informativeText = String(localized: "If you quit now, files already moved stay on the drive and the rest stay on this Mac. Move the year again to finish.")
        } else {
            alert.messageText = active != nil ? String(localized: "An import is in progress") : String(localized: "A card is being read")
            alert.informativeText = String(localized: "If you quit now, files copied so far are kept, and you can import the rest the next time the card is inserted.")
        }
        alert.addButton(withTitle: String(localized: "Keep Going"))
        alert.addButton(withTitle: restart ? String(localized: "Restart") : String(localized: "Quit"))
        AppActivation.bringToFront()
        guard alert.runModal() == .alertSecondButtonReturn else { return false }
        copyTask?.cancel()
        analysisTask?.cancel()
        migrationTask?.cancel()
        return true
    }

    // MARK: - Moving a year to another drive

    /// Year folders in the projects folder that can be moved.
    /// The folder years are moved from: the projects folder, or the separate videos folder.
    enum YearSource: Hashable {
        case photos
        case videos
    }

    func yearsRoot(_ source: YearSource) -> URL {
        source == .videos ? settings.videosURL ?? settings.destinationURL : settings.destinationURL
    }

    func availableYears(in source: YearSource = .photos) -> [Int] {
        let root = yearsRoot(source)
        return YearMigrator.years(in: root, structures: library.yearStructures(at: root))
    }

    // MARK: - Folder structure

    /// The folder holding new projects' photos or videos by default.
    func defaultRoot(_ branch: FolderStructure.Branch) -> URL {
        branch == .photo ? settings.destinationURL : settings.videosURL ?? settings.destinationURL
    }

    /// The folder structure new projects' photos or videos get. With different folders for photos
    /// and videos, without the Photo / Video level (left out when projects are created).
    func folderStructure(_ branch: FolderStructure.Branch) -> FolderStructure {
        library.structure(branch, at: defaultRoot(branch))
    }

    /// Photos and videos go to different folders, so the Photo / Video level is left out.
    var hasSeparateFolders: Bool { settings.videosURL != nil }

    /// Saves the folder structures for new projects. Shows an alert and returns false when a
    /// projects folder can't be written.
    @discardableResult
    func saveFolderStructures(photo: FolderStructure, video: FolderStructure) -> Bool {
        let photoRoot = defaultRoot(.photo)
        let videoRoot = defaultRoot(.video)
        let saved = library.setStructure(photo, for: .photo, at: photoRoot)
            && library.setStructure(video, for: .video, at: videoRoot)
        guard saved else {
            let folders = settings.abbreviatedVideos.map { "\(settings.abbreviatedDestination) / \($0)" } ?? settings.abbreviatedDestination
            showAlert(
                String(localized: "The folder structure wasn’t saved"),
                String(localized: "\(folders) can’t be written. If it’s on an external drive, connect it and try again.")
            )
            return false
        }
        log.write([
            "Folder structure for new projects:",
            "    Photos (\(photoRoot.path)): " + photo.examplePath(.photo).joined(separator: "/"),
            "    Videos (\(videoRoot.path)): " + video.examplePath(.video).joined(separator: "/"),
        ])
        return true
    }

    /// Asks where to move `year` (from the photos or the videos folder), confirms, then moves it in
    /// the background.
    func moveYear(_ year: Int, from source: YearSource = .photos) {
        guard migration == nil else { return }
        let yearText = String(year)
        guard active == nil, importQueue.isEmpty else {
            showAlert(String(localized: "Wait for the import to finish"), String(localized: "\(yearText) can be moved once the current import is done."))
            return
        }

        let panel = NSOpenPanel()
        panel.title = String(localized: "Move \(yearText) to Another Drive")
        panel.message = String(localized: "Choose a folder on the drive, for example a Projects folder on your SSD. \(yearText) is moved into it with the same folder structure.")
        panel.prompt = String(localized: "Move Here")
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.canCreateDirectories = true
        panel.allowsMultipleSelection = false
        panel.directoryURL = URL(fileURLWithPath: settings.lastMigrationPath ?? "/Volumes", isDirectory: true)
        AppActivation.bringToFront()
        guard panel.runModal() == .OK, let destinationRoot = panel.url else { return }

        let sourceRoot = yearsRoot(source)
        if destinationRoot.standardizedFileURL.path == sourceRoot.standardizedFileURL.path {
            showAlert(String(localized: "Choose another folder"), String(localized: "\(yearText) is already in that folder. Pick a folder on the other drive."))
            return
        }

        let driveName = (try? destinationRoot.resourceValues(forKeys: [.volumeLocalizedNameKey]))?.volumeLocalizedName
            ?? destinationRoot.lastPathComponent
        // The year folder as it's named ("2026", or "Leto 2026" with a structure that names it so).
        let folderName = YearMigrator.yearFolderNames(year, structures: library.yearStructures(at: sourceRoot))
            .first { FileManager.default.fileExists(atPath: sourceRoot.appendingPathComponent($0).path) } ?? yearText
        let target = (destinationRoot.appendingPathComponent(folderName).path as NSString).abbreviatingWithTildeInPath
        let origin = (sourceRoot.appendingPathComponent(folderName).path as NSString).abbreviatingWithTildeInPath
        let confirm = NSAlert()
        confirm.alertStyle = .warning
        confirm.messageText = String(localized: "Move \(yearText) to “\(driveName)”?")
        confirm.informativeText = String(localized: "Everything in \(origin), including photos, videos and editing projects, is copied to \(target). Each file is checked against the original and then deleted from this Mac.")
            + "\n\n"
            + String(localized: "Projects from \(yearText) will open from “\(driveName)” from now on. New projects still go to this Mac. Editing projects that link to these files (Premiere Pro, DaVinci Resolve, …) may ask you to relink them once.")
        confirm.addButton(withTitle: String(localized: "Move"))
        confirm.addButton(withTitle: String(localized: "Cancel"))
        AppActivation.bringToFront()
        guard confirm.runModal() == .alertFirstButtonReturn else { return }

        settings.lastMigrationPath = destinationRoot.path
        startMigration(year: year, from: sourceRoot, to: destinationRoot, driveName: driveName)
    }

    func cancelMigration() {
        migrationStopReason = String(localized: "Stopped. Files already moved are on the drive and the rest are still on this Mac. Move the year again to finish.")
        migrationTask?.cancel()
    }

    private func startMigration(year: Int, from sourceRoot: URL, to destinationRoot: URL, driveName: String) {
        let current = ActiveMigration(year: year, destinationRoot: destinationRoot, driveName: driveName)
        let migrationID = current.id
        migration = current
        migrationStopReason = nil
        log.write("Moving \(current.yearText) from \(sourceRoot.path) to \(destinationRoot.path)")
        notify(String(localized: "Moving \(current.yearText) to “\(driveName)”"), String(localized: "Keep the drive connected until it’s finished."))
        let structures = library.yearStructures(at: sourceRoot)

        migrationTask = Task.detached(priority: .userInitiated) { [self] in
            let activity = ProcessInfo.processInfo.beginActivity(
                options: [.userInitiated, .idleSystemSleepDisabled],
                reason: "Moving a year of projects to another drive"
            )
            defer { ProcessInfo.processInfo.endActivity(activity) }

            let outcome: Result<MigrationResult, Error>
            do {
                let result = try YearMigrator().moveYear(year, from: sourceRoot, to: destinationRoot, structures: structures) { progress in
                    Task { @MainActor in self.updateMigration(progress, migrationID: migrationID) }
                }
                outcome = .success(result)
            } catch {
                outcome = .failure(error)
            }
            await self.migrationFinished(current, sourceRoot: sourceRoot, outcome: outcome)
        }
    }

    private func updateMigration(_ progress: BackupProgress, migrationID: UUID) {
        guard var current = migration, current.id == migrationID else { return }
        if progress.phase == .copying, current.copyStartedAt == nil {
            current.copyStartedAt = Date()
        }
        current.progress = progress
        migration = current
    }

    private func migrationFinished(_ finished: ActiveMigration, sourceRoot: URL, outcome: Result<MigrationResult, Error>) {
        guard migration?.id == finished.id else { return }
        migration = nil
        migrationTask = nil
        let year = finished.yearText

        switch outcome {
        case .success(let result):
            let relinked = library.moveProjects(year: finished.year, from: sourceRoot, to: finished.destinationRoot)
            let movedCount = result.filesMoved + result.duplicatesRemoved
            let moved = "\(Format.count(movedCount, "file")) (\(Format.bytes(result.bytesMoved)))"
            var lines = [
                "Moved \(year) to \(result.destination.path): \(result.filesMoved) copied, "
                    + "\(result.duplicatesRemoved) already there, \(result.failures.count) failed, "
                    + "\(result.itemsLeftBehind) left on this Mac; \(relinked) project(s) now open from \(finished.driveName)",
            ]
            lines += result.failures.prefix(500).map { "    FAILED \($0.relativePath): \($0.message)" }
            log.write(lines)
            recordMigration(result.isComplete ? .completed : .completedWithErrors, finished, result: result)
            if result.isComplete {
                notify(String(localized: "\(year) moved to “\(finished.driveName)”"), String(localized: "Moved \(moved). Projects from \(year) now open from the drive."))
            } else {
                let stayed = result.failures.count + result.itemsLeftBehind
                notify(
                    String(localized: "\(year) moved, with exceptions"),
                    String(localized: "Moved \(moved).") + " "
                        + Plural.text(stayed, "{0:N0} item stayed on this Mac. Open the log for details.", "{0:N0} items stayed on this Mac. Open the log for details.")
                )
            }
        case .failure(let error):
            let cancelled = error is CancellationError
            let message = cancelled
                ? migrationStopReason ?? String(localized: "Stopped. Move the year again to finish.")
                : error.localizedDescription
            log.write("Moving \(year) stopped: \(message)")
            recordMigration(cancelled ? .cancelled : .failed, finished, result: nil, message: message)
            notify(cancelled ? String(localized: "Move stopped") : String(localized: "Couldn’t move \(year)"), message)
        }
        migrationStopReason = nil
        startNextImport()
    }

    private func recordMigration(_ outcome: HistoryEntry.Outcome, _ migration: ActiveMigration, result: MigrationResult?, message: String? = nil) {
        appendHistory(HistoryEntry(
            title: String(localized: "Moved \(migration.yearText)"),
            cardName: migration.driveName,
            cardID: "",
            date: Date(),
            outcome: outcome,
            filesCopied: result.map { $0.filesMoved + $0.duplicatesRemoved } ?? 0,
            bytesCopied: result?.bytesMoved ?? 0,
            filesAlreadyBackedUp: result?.duplicatesRemoved ?? 0,
            failedFiles: result.map { $0.failures.count + $0.itemsLeftBehind } ?? 0,
            message: message,
            folderPath: (result?.destination ?? migration.destinationRoot).path,
            kind: .migration
        ))
    }

    // MARK: - Helpers

    private func showAlert(_ title: String, _ message: String) {
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = message
        AppActivation.bringToFront()
        _ = alert.runModal()
    }

    private func notify(_ title: String, _ body: String) {
        guard settings.notificationsEnabled else { return }
        notifier.post(title: title, body: body)
    }

    /// An auto-import app only works while it's running, so start at login by default once it's
    /// installed in /Applications. The user can turn this off in Settings.
    private func configureLoginItemOnFirstLaunch() {
        let defaults = UserDefaults.standard
        guard !defaults.bool(forKey: Self.loginItemConfiguredKey),
              Bundle.main.bundlePath.hasPrefix("/Applications/")
        else { return }
        defaults.set(true, forKey: Self.loginItemConfiguredKey)
        do {
            try LoginItem.setEnabled(true)
        } catch {
            log.write("Couldn’t add the login item: \(error.localizedDescription)")
        }
        launchAtLogin = LoginItem.isEnabled
    }
}
