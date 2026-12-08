import Foundation

public struct MigrationResult: Sendable {
    /// The year folder on the new drive.
    public let destination: URL
    public let filesMoved: Int
    public let bytesMoved: Int64
    /// Files that were already on the new drive with identical contents; the old copy was removed.
    public let duplicatesRemoved: Int
    public let failures: [BackupFailure]
    /// Files, links or folders still in the old year folder afterwards.
    public let itemsLeftBehind: Int

    public var isComplete: Bool { failures.isEmpty && itemsLeftBehind == 0 }
}

/// Moves a whole year folder (e.g. Projects/2026) to another drive, keeping its structure.
///
/// Each file is copied, read back and checked with SHA-256, and only then deleted from the old
/// location. Stopping half-way is safe: every file is either moved, or still in its old place.
/// Running it again finishes the job: files already on the new drive with identical contents are
/// recognised (byte for byte) and removed from the old location. A different file that happens to
/// have the same name on the new drive is kept, and the moved one is saved as "name (1).ext".
public struct YearMigrator {
    private let fileManager: FileManager

    public init(fileManager: FileManager = .default) {
        self.fileManager = fileManager
    }

    /// The year folders (2025, 2026, …) inside a projects folder, oldest first. A year folder is named
    /// as one of `structures` names it ("2026", "Leto 2026"); a plain "2026" always counts.
    public static func years(in root: URL, structures: [FolderStructure] = [], fileManager: FileManager = .default) -> [Int] {
        guard let names = try? fileManager.contentsOfDirectory(atPath: root.path) else { return [] }
        let known = [FolderStructure.standard] + structures
        let years = names.compactMap { name -> Int? in
            guard let year = known.lazy.compactMap({ $0.year(ofFolder: name) }).first else { return nil }
            var isDirectory: ObjCBool = false
            guard fileManager.fileExists(atPath: root.appendingPathComponent(name).path, isDirectory: &isDirectory),
                  isDirectory.boolValue
            else { return nil }
            return year
        }
        return Array(Set(years)).sorted()
    }

    /// The names of a year's folders in a projects folder: "2026", and as `structures` name it.
    public static func yearFolderNames(_ year: Int, structures: [FolderStructure] = []) -> [String] {
        var names: [String] = []
        for structure in [FolderStructure.standard] + structures {
            let name = structure.yearFolderName(year)
            if !names.contains(where: { $0.caseInsensitiveCompare(name) == .orderedSame }) { names.append(name) }
        }
        return names
    }

    /// Moves the year's folders (`sourceRoot/2026`, and `sourceRoot/Leto 2026` for a structure that
    /// names it so) to `destinationRoot`, each under its own name.
    public func moveYear(
        _ year: Int,
        from sourceRoot: URL,
        to destinationRoot: URL,
        structures: [FolderStructure] = [],
        progress: @escaping BackupEngine.ProgressHandler = { _ in }
    ) throws -> MigrationResult {
        let names = Self.yearFolderNames(year, structures: structures).filter { name in
            var isDirectory: ObjCBool = false
            return fileManager.fileExists(atPath: sourceRoot.standardizedFileURL.appendingPathComponent(name).path, isDirectory: &isDirectory)
                && isDirectory.boolValue
        }
        guard !names.isEmpty else {
            let missing = sourceRoot.standardizedFileURL.appendingPathComponent(String(year), isDirectory: true)
            throw BackupError.sourceUnreadable(path: missing.path, reason: String(localized: "There is no \(String(year)) folder."))
        }
        var total: MigrationResult?
        for name in names {
            let moved = try moveFolder(name, from: sourceRoot, to: destinationRoot, progress: progress)
            guard let sum = total else {
                total = moved
                continue
            }
            total = MigrationResult(
                destination: sum.destination,
                filesMoved: sum.filesMoved + moved.filesMoved,
                bytesMoved: sum.bytesMoved + moved.bytesMoved,
                duplicatesRemoved: sum.duplicatesRemoved + moved.duplicatesRemoved,
                failures: sum.failures + moved.failures,
                itemsLeftBehind: sum.itemsLeftBehind + moved.itemsLeftBehind
            )
        }
        return total!
    }

    /// Moves `sourceRoot/<name>` to `destinationRoot/<name>`.
    private func moveFolder(
        _ name: String,
        from sourceRoot: URL,
        to destinationRoot: URL,
        progress: @escaping BackupEngine.ProgressHandler
    ) throws -> MigrationResult {
        let source = sourceRoot.standardizedFileURL.appendingPathComponent(name, isDirectory: true)
        let destination = destinationRoot.standardizedFileURL.appendingPathComponent(name, isDirectory: true)
        let sourcePath = fileManager.canonicalPath(of: source)
        let destinationPath = fileManager.canonicalPath(of: destination)
        if sourcePath == destinationPath || sourcePath.hasPrefix(destinationPath + "/") {
            throw BackupError.destinationIsSource
        }
        guard fileManager.fileExists(atPath: destinationRoot.path) else {
            throw BackupError.destinationUnavailable(path: destinationRoot.path)
        }

        let scan = try CardScanner(fileManager: fileManager).scan(source)
        let items = scan.files.map { file -> CopyItem in
            let folder = (file.relativePath as NSString).deletingLastPathComponent
            let target = folder.isEmpty ? destination : destination.appendingPathComponent(folder, isDirectory: true)
            return CopyItem(file: file, targetDirectory: target)
        }
        // Recreate every folder, including empty ones such as an unused Export folder.
        let folders = scan.directories.map { destination.appendingPathComponent($0, isDirectory: true) }

        var deleteFailures: [BackupFailure] = []
        var duplicatesRemoved = 0
        let engine = BackupEngine(options: BackupOptions(verifyCopies: true, compareDuplicateContents: true))
        let result = try engine.copy(
            items,
            from: source,
            to: destination,
            createFolders: folders,
            fileCompleted: { done in
                do {
                    try fileManager.removeItem(at: done.source.url)
                    if !done.wasCopied { duplicatesRemoved += 1 }
                } catch {
                    deleteFailures.append(BackupFailure(
                        relativePath: done.source.relativePath,
                        message: String(localized: "Copied and verified, but the original couldn’t be deleted: \(error.localizedDescription)")
                    ))
                }
            },
            progress: progress
        )

        let leftBehind = removeEmptyFolders(source)

        return MigrationResult(
            destination: destination,
            filesMoved: result.filesCopied,
            bytesMoved: result.bytesCopied,
            duplicatesRemoved: duplicatesRemoved,
            failures: scan.failures + result.failures + deleteFailures,
            itemsLeftBehind: leftBehind
        )
    }

    /// Deletes Finder metadata and empty folders, deepest first. Returns how many items remain.
    private func removeEmptyFolders(_ root: URL) -> Int {
        let keys: Set<URLResourceKey> = [.isDirectoryKey, .isSymbolicLinkKey]

        func clean(_ directory: URL) -> Int {
            guard let children = try? fileManager.contentsOfDirectory(
                at: directory,
                includingPropertiesForKeys: Array(keys),
                options: []
            ) else { return 1 }

            var remaining = 0
            for child in children {
                let name = child.lastPathComponent
                let values = try? child.resourceValues(forKeys: keys)
                if values?.isDirectory == true, values?.isSymbolicLink != true {
                    let inside = clean(child)
                    if inside > 0 {
                        remaining += inside
                    } else if (try? fileManager.removeItem(at: child)) == nil {
                        remaining += 1
                    }
                } else if name == ".DS_Store" || name.hasPrefix("._") {
                    try? fileManager.removeItem(at: child)
                } else {
                    remaining += 1
                }
            }
            return remaining
        }

        let remaining = clean(root)
        if remaining == 0 {
            try? fileManager.removeItem(at: root)
        }
        return remaining
    }
}
