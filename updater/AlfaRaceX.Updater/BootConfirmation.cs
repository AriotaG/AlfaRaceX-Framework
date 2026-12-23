namespace AlfaRaceX.Updater;

// P1-3: a verified Flash write is not a started application. After DFU Leave the
// updater observes the USB bus and reports one of three outcomes, never "completed"
// for an unobserved boot.
internal enum BootState
{
    // The module re-enumerated as its own ARX volume and VERSION.TXT matches the release.
    Confirmed,
    // The DFU device left the bus, but no ARX volume was seen (expected for C1 with
    // USB diagnostics off): the application may be running, the boot is not proven.
    DfuExitedOnly,
    // An ARX volume of this role reported another version.
    VersionMismatch,
    // The DFU device is still present, or nothing could be observed.
    NotConfirmed,
}

internal sealed record FlashOutcome(string Role, BootState Boot, string? ReadVersion, string Detail)
{
    public bool BootConfirmed => Boot == BootState.Confirmed;
}

// One look at the bus. VersionText is the content of VERSION.TXT on the volume labelled
// ALFARACEX<role>, or null when no such volume is mounted.
internal sealed record BootObservation(bool DfuStillPresent, string? VersionText);

internal interface IBootProbe
{
    BootObservation Observe(string role, string dfuDevicePath);
}

internal static class BootConfirmation
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultPoll = TimeSpan.FromMilliseconds(500);

    // Firmware writes "ALFARACEX V.<version>\r\n" (arx_stm32f072_usb.c, msc_version_text).
    public static string? ParseVersion(string? text)
    {
        if (text is null) return null;
        string line = text.Split('\n')[0].Trim();
        const string prefix = "ALFARACEX V.";
        return line.StartsWith(prefix, StringComparison.Ordinal) && line.Length > prefix.Length
            ? line[prefix.Length..]
            : null;
    }

    public static FlashOutcome Wait(
        IBootProbe? probe,
        string role,
        string dfuDevicePath,
        string? expectedVersion,
        bool leaveAcknowledged,
        CancellationToken ct,
        TimeSpan? timeout = null,
        TimeSpan? poll = null,
        Func<DateTime>? now = null,
        Action<TimeSpan, CancellationToken>? sleep = null)
    {
        string leave = leaveAcknowledged ? "uscita DFU accettata" : "uscita DFU senza risposta";
        if (probe is null)
            return new FlashOutcome(role, BootState.NotConfirmed, null,
                $"Flash verificata; {leave}; verifica dell'avvio non disponibile.");

        now ??= () => DateTime.UtcNow;
        sleep ??= (d, token) => token.WaitHandle.WaitOne(d);
        DateTime deadline = now() + (timeout ?? DefaultTimeout);
        bool dfuGone = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            BootObservation seen;
            try { seen = probe.Observe(role, dfuDevicePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                seen = new BootObservation(true, null);
            }
            dfuGone |= !seen.DfuStillPresent;
            string? version = ParseVersion(seen.VersionText);
            if (version is not null)
            {
                if (expectedVersion is null || string.Equals(version, expectedVersion, StringComparison.Ordinal))
                    return new FlashOutcome(role, BootState.Confirmed, version,
                        $"Flash verificata; avvio confermato: il modulo {role} risponde come ALFARACEX{role} V.{version}.");
                return new FlashOutcome(role, BootState.VersionMismatch, version,
                    $"Flash verificata, ma il modulo {role} riporta V.{version} invece di V.{expectedVersion}.");
            }
            if (now() >= deadline) break;
            sleep(poll ?? DefaultPoll, ct);
        }
        return dfuGone
            ? new FlashOutcome(role, BootState.DfuExitedOnly, null,
                $"Flash verificata; {leave}; il dispositivo DFU è uscito ma il modulo {role} non è visibile su USB: avvio non confermato.")
            : new FlashOutcome(role, BootState.NotConfirmed, null,
                $"Flash verificata; {leave}; il dispositivo è ancora in DFU: avvio non confermato.");
    }
}

// Windows observation: DFU presence through SetupAPI and the ARX MSC volume by label.
internal sealed class WindowsBootProbe : IBootProbe
{
    public BootObservation Observe(string role, string dfuDevicePath)
    {
        bool dfu = UsbDeviceEnumerator.FindDfuPaths()
            .Any(p => string.Equals(p, dfuDevicePath, StringComparison.OrdinalIgnoreCase));
        string label = "ALFARACEX" + role;
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Removable || !drive.IsReady ||
                    !string.Equals(drive.VolumeLabel, label, StringComparison.OrdinalIgnoreCase))
                    continue;
                string file = Path.Combine(drive.RootDirectory.FullName, "VERSION.TXT");
                if (!File.Exists(file)) continue;
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var buffer = new byte[128];
                int n = stream.Read(buffer, 0, buffer.Length);
                return new BootObservation(dfu, System.Text.Encoding.ASCII.GetString(buffer, 0, n));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new BootObservation(dfu, null);
    }
}
