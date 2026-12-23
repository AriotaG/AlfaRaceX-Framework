using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Diagnostics;

namespace AlfaRaceX.Updater;

internal sealed record BackupResult(
    string Role,
    string BinPath,
    string MetadataPath,
    string Sha256,
    int Size)
{
    public string? DevicePath { get; init; }
    public TimeSpan Elapsed { get; init; }
}

// Nested worker progress must preserve operation order; the outer UI progress
// object is responsible for dispatching to its synchronization context.
internal sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

internal sealed class BackupMetadata
{
    public string Product { get; set; } = "AlfaRaceX";
    public string Role { get; set; } = "";
    public string UpdaterVersion { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public uint FlashStart { get; set; }
    public int FlashSize { get; set; }
    public string Sha256 { get; set; } = "";
    public string FileName { get; set; } = "";
    public string? DevicePath { get; set; }
    public string RoleEvidence { get; set; } = "user-selected; physical MCU role not verified";
    public string Scope { get; set; } = "internal-flash-only; excludes option bytes, OTP and system ROM";
}

internal sealed class BackupRestoreService
{
    private readonly Func<IDfuDevice> _openDevice;
    public BackupRestoreService(Func<IDfuDevice>? openDevice = null) => _openDevice = openDevice ?? (() => DfuDevice.OpenSingle());

    public const uint FlashStart = 0x08000000u;
    public const int FlashSize = 0x20000;

    private static readonly HashSet<string> ValidRoles =
        new(StringComparer.OrdinalIgnoreCase) { "BH", "C2", "C1" };

    public Task<BackupResult> BackupAsync(
        string role,
        string destinationFolder,
        IProgress<(string Message, int Progress)> progress,
        Action<string> log,
        CancellationToken ct)
    {
        role = NormalizeRole(role);

        return Task.Run(() =>
        {
            var elapsed = Stopwatch.StartNew();
            Directory.CreateDirectory(destinationFolder);

            progress.Report(($"Connessione DFU {role}...", 0));
            using var dfu = _openDevice();

            log($"Backup {role}: lettura completa Flash interna.");
            byte[] data = dfu.ReadMemory(
                FlashStart,
                FlashSize,
                null,
                ct,
                bytes => progress.Report(($"Backup {role}: letti {bytes:N0} / {FlashSize:N0} byte · {elapsed.Elapsed.TotalSeconds:F1} s", (int)((long)bytes * 95 / FlashSize))));

            ct.ThrowIfCancellationRequested();
            progress.Report(($"Backup {role}: lettura completata. Salvataggio e verifica SHA-256...", 95));
            BackupResult result = SaveSnapshot(role, destinationFolder, data, dfu.DevicePath) with { Elapsed = elapsed.Elapsed };
            log($"Backup {role}: SHA-256 {result.Sha256}.");
            progress.Report(($"Backup {role} completato.", 100));
            return result;
        }, ct);
    }

    // Saves the bytes already read from the device. This does not prove physical MCU identity.
    internal static BackupResult SaveSnapshot(string role, string destinationFolder, byte[] data, string? devicePath = null)
    {
        role = NormalizeRole(role);
        if (data.Length != FlashSize)
            throw new InvalidDataException($"Backup incompleto: attesi {FlashSize} byte, trovati {data.Length}.");
        Directory.CreateDirectory(destinationFolder);
        string hash = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        DateTime created = DateTime.UtcNow;
        string name = $"AlfaRaceX-{role}-backup-{created:yyyyMMdd-HHmmss-fffffff}-{Guid.NewGuid():N}.bin";
        string binPath = Path.Combine(destinationFolder, name);
        using (var file = new FileStream(binPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(data);
            file.Flush(flushToDisk: true);
        }
        using (var saved = File.OpenRead(binPath))
        {
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(saved)), hash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Verifica del backup scritto su disco fallita.");
        }
        var metadata = new BackupMetadata
        {
            Role = role, UpdaterVersion = AppConstants.UpdaterVersion, CreatedUtc = created,
            FlashStart = FlashStart, FlashSize = data.Length, Sha256 = hash, FileName = name,
            DevicePath = devicePath
        };
        string metadataPath = Path.ChangeExtension(binPath, ".json");
        using (var file = new FileStream(metadataPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, metadata, new JsonSerializerOptions { WriteIndented = true });
            file.Flush(flushToDisk: true);
        }
        return new BackupResult(role, binPath, metadataPath, hash, data.Length) { DevicePath = devicePath };
    }

    // Import owns a verified copy; removable source media is never a catalog dependency.
    internal static BackupResult ImportSnapshot(string role, string sourcePath, string destinationFolder)
    {
        role = NormalizeRole(role);
        var (data, _) = ReadValidatedSnapshot(role, sourcePath, null, requireIntegrity: false);
        return SaveSnapshot(role, destinationFolder, data);
    }

    private static (byte[] Data, string Hash) ReadValidatedSnapshot(
        string role, string binPath, string? expectedSha256, bool requireIntegrity)
    {
        // Keep memory bounded and deny concurrent writes while taking the snapshot.
        using var input = new FileStream(binPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length != FlashSize)
            throw new InvalidDataException($"Backup non valido: attesi {FlashSize} byte, trovati {input.Length}.");
        byte[] data = new byte[FlashSize];
        input.ReadExactly(data);
        if (input.ReadByte() != -1)
            throw new InvalidDataException("Dimensione del backup cambiata durante la lettura.");
        string? detectedRole = DetectRole(binPath);
        if (detectedRole is not null && !string.Equals(role, detectedRole, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Il backup risulta associato al modulo {detectedRole}, ma hai selezionato {role}.");
        string hash = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        if (requireIntegrity && expectedSha256 is null && !File.Exists(Path.ChangeExtension(binPath, ".json")))
            throw new InvalidDataException("Ripristino rifiutato: manca un hash registrato o un metadato di integrità.");
        if (expectedSha256 is not null && !string.Equals(hash, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Il backup è cambiato dopo la catalogazione. Ripristino rifiutato.");
        VerifyMetadataIfPresent(role, binPath, hash);
        if (requireIntegrity) ValidateBootableImage(data);
        return (data, hash);
    }

    // A restore must leave an application that can start: initial stack pointer inside the
    // 16 KiB RAM (linker scripts: 0x20000000 + 16K) and a Thumb reset vector inside the
    // 128 KiB image. A blank (0xFF) or zeroed snapshot is kept as evidence but never written.
    internal static void ValidateBootableImage(byte[] data)
    {
        if (data.Length < 8) throw new InvalidDataException("Backup senza tabella dei vettori.");
        uint sp = BitConverter.ToUInt32(data, 0);
        uint reset = BitConverter.ToUInt32(data, 4);
        bool spOk = sp > 0x20000000u && sp <= 0x20004000u && sp % 4 == 0;
        bool resetOk = (reset & 1u) == 1u && reset >= FlashStart + 8 && reset < FlashStart + (uint)FlashSize;
        if (!spOk || !resetOk)
            throw new InvalidDataException(
                $"Ripristino rifiutato: il backup non contiene un firmware avviabile (SP 0x{sp:X8}, reset 0x{reset:X8}).");
    }

    public Task RestoreAsync(
        string role,
        string binPath,
        IProgress<(string Message, int Progress)> progress,
        Action<string> log,
        CancellationToken ct,
        string? expectedSha256 = null,
        string? safetyBackupFolder = null,
        Action<BackupResult>? backupCreated = null,
        Func<string, string, bool>? confirmTarget = null,
        IReadOnlyList<RoleSignature>? roleSignatures = null,
        Func<RoleIdentification, BackupResult, bool>? confirmOverride = null)
    {
        role = NormalizeRole(role);

        return Task.Run(() =>
        {
            var (data, hash) = ReadValidatedSnapshot(role, binPath, expectedSha256, requireIntegrity: true);

            progress.Report(($"Connessione DFU {role}...", 0));
            using var dfu = _openDevice();

            RequireTargetConfirmation(dfu, role, confirmTarget, log, ct);
            var (safety, installed) = CaptureSafetyBackupWithData(dfu, role, safetyBackupFolder, log, ct, backupCreated);
            ct.ThrowIfCancellationRequested();
            RoleIdentifier.Enforce(role, installed, roleSignatures, safety, confirmOverride, log);
            ct.ThrowIfCancellationRequested();
            log($"Ripristino {role}: SHA-256 {hash}.");
            var restoreProgress = new InlineProgress<int>(p =>
                progress.Report(($"Ripristino {role}: programmazione e verifica...", p)));

            dfu.ProgramRawAndVerify(
                FlashStart,
                data,
                AppConstants.FlashPageSize,
                restoreProgress,
                log,
                ct);

            try
            {
                dfu.Leave(FlashStart);
            }
            catch (IOException ex)
            {
                log($"{role}: Flash verificata; riavvio non confermato: {ex.Message}");
            }

            progress.Report(($"Ripristino {role} completato.", 100));
        }, ct);
    }

    internal static void RequireTargetConfirmation(IDfuDevice device, string role,
        Func<string, string, bool>? confirmTarget, Action<string> log, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (confirmTarget is null || string.IsNullOrWhiteSpace(device.DevicePath))
            throw new InvalidOperationException("Scrittura DFU bloccata: manca la conferma del modulo fisico sul dispositivo aperto.");
        if (!confirmTarget(role, device.DevicePath))
            throw new OperationCanceledException("Scrittura DFU annullata: modulo fisico non confermato.");
        ct.ThrowIfCancellationRequested();
        log($"Ruolo {role} confermato manualmente per {device.DevicePath}; il VID/PID DFU non identifica il ruolo. Stessa sessione per backup e scrittura.");
    }

    internal static BackupResult CaptureSafetyBackup(IDfuDevice device, string role, string? folder,
        Action<string> log, CancellationToken ct, Action<BackupResult>? backupCreated) =>
        CaptureSafetyBackupWithData(device, role, folder, log, ct, backupCreated).Backup;

    // Returns the exact bytes that were saved and verified, so role identification
    // inspects the same image that the operator can restore.
    internal static (BackupResult Backup, byte[] Data) CaptureSafetyBackupWithData(IDfuDevice device, string role,
        string? folder, Action<string> log, CancellationToken ct, Action<BackupResult>? backupCreated)
    {
        ct.ThrowIfCancellationRequested();
        folder ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlfaRaceX", "Backups");
        log($"Backup preventivo {role}: lettura prima di ogni cancellazione Flash.");
        byte[] data = device.ReadMemory(FlashStart, FlashSize, null, ct);
        ct.ThrowIfCancellationRequested();
        BackupResult backup = SaveSnapshot(role, folder, data, device.DevicePath);
        backupCreated?.Invoke(backup);
        log($"Backup preventivo verificato: {backup.BinPath}; SHA-256 {backup.Sha256}.");
        return (backup, data);
    }

    private static void VerifyMetadataIfPresent(
        string role,
        string binPath,
        string actualHash)
    {
        string metadataPath = Path.ChangeExtension(binPath, ".json");
        if (!File.Exists(metadataPath))
            return;

        BackupMetadata? metadata;
        try
        {
            metadata = JsonSerializer.Deserialize<BackupMetadata>(File.ReadAllText(metadataPath));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Metadati backup JSON non validi: {metadataPath}.", ex);
        }

        if (metadata is null)
            throw new InvalidDataException("Metadati backup non validi.");

        if (!string.Equals(metadata.Role, role, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"I metadati indicano il modulo {metadata.Role}, non {role}.");

        if (metadata.FlashStart != FlashStart ||
            metadata.FlashSize != FlashSize)
            throw new InvalidDataException(
                "I metadati del backup non corrispondono alla Flash STM32F072 attesa.");

        if (!string.Equals(
            metadata.Sha256,
            actualHash,
            StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "SHA-256 del backup diverso da quello registrato nei metadati.");
    }

    private static string NormalizeRole(string role)
    {
        role = (role ?? string.Empty).Trim().ToUpperInvariant();
        if (!ValidRoles.Contains(role))
            throw new ArgumentException("Ruolo modulo non valido.", nameof(role));
        return role;
    }

    private static string? DetectRole(string binPath)
    {
        string name = Path.GetFileName(binPath).ToUpperInvariant();

        foreach (string role in ValidRoles)
        {
            if (Regex.IsMatch(
                name,
                $@"(^|[-_]){Regex.Escape(role)}([-_.]|$)",
                RegexOptions.CultureInvariant))
                return role;
        }

        return null;
    }
}
