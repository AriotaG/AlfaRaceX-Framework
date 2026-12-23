namespace AlfaRaceX.Updater;

internal sealed class UpdateCoordinator
{
    private readonly ManifestClient _client = new();
    private readonly Func<IDfuDevice> _openDevice;
    private readonly IBootProbe? _bootProbe;
    private readonly Func<DateTime>? _now;
    private readonly Action<TimeSpan, CancellationToken>? _sleep;

    // Production: real DFU device and Windows boot probe. Tests inject both.
    public UpdateCoordinator(Func<IDfuDevice>? openDevice = null, IBootProbe? bootProbe = null,
        Func<DateTime>? now = null, Action<TimeSpan, CancellationToken>? sleep = null)
    {
        _openDevice = openDevice ?? (() => DfuDevice.OpenSingle());
        _bootProbe = openDevice is null ? bootProbe ?? new WindowsBootProbe() : bootProbe;
        _now = now;
        _sleep = sleep;
    }

    public Task<UpdaterManifest> LoadUpdaterManifestAsync(CancellationToken ct) =>
        _client.GetUpdaterManifestAsync(AppConstants.UpdaterManifestUrl, ct);

    public Task<UpdateManifest> LoadManifestAsync(CancellationToken ct) =>
        _client.GetManifestAsync(AppConstants.DefaultManifestUrl, ct);

    public async Task<IReadOnlyList<PreparedFirmware>> PrepareAsync(
        UpdateManifest manifest,
        IProgress<(string Message, int Progress)> progress,
        CancellationToken ct)
    {
        ManifestClient.ValidateManifest(manifest);
        string root = Path.Combine(Path.GetTempPath(), "AlfaRaceX-Updater", manifest.Version);
        var prepared = new List<PreparedFirmware>();

        foreach (FirmwareTarget target in manifest.Targets)
        {
            progress.Report(($"Download {target.Label}...", 0));
            var downloadProgress = new InlineProgress<int>(p =>
                progress.Report(($"Download {target.Label}...", p)));

            string path = await _client.DownloadVerifiedAsync(
                target, root, downloadProgress, ct);

            IntelHexImage image = IntelHexImage.Load(path);
            image.ValidateApplicationRange(
                target.ApplicationStart,
                target.ApplicationLimitExclusive);

            prepared.Add(new PreparedFirmware(target, path, image));
        }

        progress.Report(("Firmware verificati.", 100));
        return prepared;
    }

    public Task<FlashOutcome> FlashAsync(
        PreparedFirmware firmware,
        IProgress<(string Message, int Progress)> progress,
        Action<string> log,
        CancellationToken ct,
        string? safetyBackupFolder = null,
        Action<BackupResult>? backupCreated = null,
        Func<string, string, bool>? confirmTarget = null,
        IReadOnlyList<RoleSignature>? roleSignatures = null,
        Func<RoleIdentification, BackupResult, bool>? confirmOverride = null,
        string? expectedVersion = null)
    {
        return Task.Run(() =>
        {
            progress.Report(($"Connessione {firmware.Target.Label}...", 0));
            ManifestClient.ValidateTarget(firmware.Target);
            firmware.Image.ValidateApplicationRange(firmware.Target.ApplicationStart, firmware.Target.ApplicationLimitExclusive);
            FlashMap.AssertUpdatePages(firmware.Target.Id, firmware.Image.TouchedPages(AppConstants.FlashPageSize));
            string devicePath;
            bool leaveAcknowledged = true;
            using (var dfu = _openDevice())
            {
                BackupRestoreService.RequireTargetConfirmation(dfu, firmware.Target.Id, confirmTarget, log, ct);
                var (safety, installed) = BackupRestoreService.CaptureSafetyBackupWithData(
                    dfu, firmware.Target.Id, safetyBackupFolder, log, ct, backupCreated);
                ct.ThrowIfCancellationRequested();
                RoleIdentifier.Enforce(firmware.Target.Id, installed, roleSignatures, safety, confirmOverride, log);
                ct.ThrowIfCancellationRequested();

                log($"Rilevato dispositivo DFU per {firmware.Target.Label}.");
                log($"HEX: 0x{firmware.Image.MinAddress:X8} - 0x{firmware.Image.MaxAddress:X8}.");

                var flashProgress = new InlineProgress<int>(p =>
                    progress.Report(($"Programmazione {firmware.Target.Label}...", p)));

                dfu.ProgramAndVerify(
                    firmware.Image,
                    AppConstants.FlashPageSize,
                    flashProgress,
                    log,
                    ct);

                log($"{firmware.Target.Label}: programmazione e verifica completate.");

                try
                {
                    dfu.Leave(firmware.Target.ApplicationStart);
                }
                catch (IOException ex)
                {
                    leaveAcknowledged = false;
                    log($"{firmware.Target.Label}: uscita DFU senza risposta: {ex.Message}");
                }
                devicePath = dfu.DevicePath;
            }

            progress.Report(($"{firmware.Target.Label}: verifica avvio...", 100));
            FlashOutcome outcome = BootConfirmation.Wait(_bootProbe, firmware.Target.Id, devicePath, expectedVersion,
                leaveAcknowledged, ct, now: _now, sleep: _sleep);
            log($"{firmware.Target.Label}: {outcome.Detail}");
            progress.Report((outcome.BootConfirmed
                ? $"{firmware.Target.Label} installato e avviato (V.{outcome.ReadVersion})."
                : $"{firmware.Target.Label} scritto e verificato; avvio da confermare.", 100));
            return outcome;
        }, ct);
    }
}
