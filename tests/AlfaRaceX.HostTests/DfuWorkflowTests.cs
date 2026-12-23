using AlfaRaceX.Updater;

// Test-only session: verifies orchestration, never USB protocol or physical hardware.
internal static class DfuWorkflowTests
{
    public static void Run(Action<string, Action> test, string root, PreparedFirmware firmware)
    {
        var progress = new Progress<(string Message, int Progress)>();
        void Check(bool value) { if (!value) throw new Exception("Unsafe DFU workflow ordering"); }
        // Test-only image with a plausible vector table (SP end of 16 KiB RAM, Thumb reset in flash).
        static byte[] Bootable(byte fill = 0x00)
        {
            byte[] b = Enumerable.Repeat(fill, BackupRestoreService.FlashSize).ToArray();
            BitConverter.GetBytes(0x20004000u).CopyTo(b, 0);
            BitConverter.GetBytes(0x080000C1u).CopyTo(b, 4);
            return b;
        }
        // Reference signature of the fake session image for a role (test-only, not a golden value).
        RoleSignature[] Known(string role, byte[] image) =>
            [new RegionRoleSignature(role, "test reference", RoleIdentifier.ApplicationSha256(role, image))];
        void Flash(Session session, string folder, Action<BackupResult>? saved = null, CancellationToken ct = default) =>
            new UpdateCoordinator(() => session).FlashAsync(firmware, progress, _ => { }, ct, folder, saved,
                (role, path) => role == firmware.Target.Id && path == session.DevicePath,
                Known(firmware.Target.Id, session.Original)).GetAwaiter().GetResult();
        void Reject<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            throw new Exception("Unsafe operation was not rejected");
        }
        test("flash saves and catalogs original bytes before write", () => {
            var session = new Session();
            Flash(session, Path.Combine(root, "pre-flash"), backup => {
                Check(File.ReadAllBytes(backup.BinPath).SequenceEqual(session.Original));
                Check(File.Exists(backup.MetadataPath));
                session.Events.Add("catalog");
            });
            Check(session.Events.SequenceEqual(new[] { "read", "catalog", "flash", "leave", "dispose" }));
        });
        test("flash without physical role confirmation never reads or writes", () => {
            var session = new Session();
            Reject<InvalidOperationException>(() => new UpdateCoordinator(() => session)
                .FlashAsync(firmware, progress, _ => { }, default, Path.Combine(root, "unconfirmed"))
                .GetAwaiter().GetResult());
            Check(session.Events.SequenceEqual(new[] { "dispose" }));
        });
        test("declined role confirmation closes the same opened device without writes", () => {
            var session = new Session(); bool asked = false;
            Reject<OperationCanceledException>(() => new UpdateCoordinator(() => session)
                .FlashAsync(firmware, progress, _ => { }, default, confirmTarget: (role, path) => {
                    Check(role == firmware.Target.Id && path == session.DevicePath);
                    asked = true; return false;
                }).GetAwaiter().GetResult());
            Check(asked && session.Events.SequenceEqual(new[] { "dispose" }));
        });
        test("failed backup read prevents flash", () => {
            var session = new Session { ReadError = true };
            Reject<IOException>(() => Flash(session, Path.Combine(root, "failed-read")));
            Check(session.Events.SequenceEqual(new[] { "read", "dispose" }));
        });
        test("failed backup storage prevents flash", () => {
            var session = new Session();
            string path = Path.Combine(root, "not-a-folder"); File.WriteAllText(path, "keep");
            Reject<IOException>(() => Flash(session, path));
            Check(!session.Events.Contains("flash") && File.ReadAllText(path) == "keep");
        });
        test("failed backup catalog prevents flash", () => {
            var session = new Session();
            Reject<IOException>(() => Flash(session, Path.Combine(root, "failed-catalog"), _ => throw new IOException("test catalog failure")));
            Check(!session.Events.Contains("flash") && session.Events.Last() == "dispose");
        });
        test("cancellation after backup prevents flash", () => {
            var session = new Session(); using var ct = new CancellationTokenSource();
            Reject<OperationCanceledException>(() => Flash(session, Path.Combine(root, "cancel-pre-flash"), _ => ct.Cancel(), ct.Token));
            Check(!session.Events.Contains("flash") && session.Events.Last() == "dispose");
        });
        test("catalog hash mismatch refuses restore before device access", () => {
            var backup = BackupRestoreService.SaveSnapshot("BH", Path.Combine(root, "restore-input"), new byte[BackupRestoreService.FlashSize]);
            bool opened = false;
            var service = new BackupRestoreService(() => { opened = true; return new Session(); });
            Reject<InvalidDataException>(() => service.RestoreAsync("BH", backup.BinPath, progress, _ => { }, default,
                new string('a', 64), Path.Combine(root, "pre-restore-failed")).GetAwaiter().GetResult());
            Check(!opened);
        });
        test("restore saves original bytes on the same device before write", () => {
            var backup = BackupRestoreService.SaveSnapshot("BH", Path.Combine(root, "restore-valid"), Bootable());
            var session = new Session(); int opens = 0;
            var service = new BackupRestoreService(() => { opens++; return session; });
            service.RestoreAsync("BH", backup.BinPath, progress, _ => { }, default, backup.Sha256,
                Path.Combine(root, "pre-restore"), saved => {
                    Check(File.ReadAllBytes(saved.BinPath).SequenceEqual(session.Original)); session.Events.Add("catalog");
                }, (role, path) => role == "BH" && path == session.DevicePath, Known("BH", session.Original)).GetAwaiter().GetResult();
            Check(opens == 1 && session.Events.SequenceEqual(new[] { "read", "catalog", "restore", "leave", "dispose" }));
        });
        test("raw restore without registered hash or metadata is rejected", () => {
            string path = Path.Combine(root, "unregistered.bin"); File.WriteAllBytes(path, new byte[BackupRestoreService.FlashSize]);
            bool opened = false;
            var service = new BackupRestoreService(() => { opened = true; return new Session(); });
            Reject<InvalidDataException>(() => service.RestoreAsync("BH", path, progress, _ => { }, default).GetAwaiter().GetResult());
            Check(!opened);
        });
        test("valid restore without role confirmation cannot write", () => {
            var backup = BackupRestoreService.SaveSnapshot("BH", Path.Combine(root, "restore-unconfirmed"), Bootable());
            var session = new Session();
            Reject<InvalidOperationException>(() => new BackupRestoreService(() => session)
                .RestoreAsync("BH", backup.BinPath, progress, _ => { }, default).GetAwaiter().GetResult());
            Check(session.Events.SequenceEqual(new[] { "dispose" }));
        });
        test("backup reports actual read counts before verified completion and preserves device evidence", () => {
            var session = new Session();
            var reports = new List<(string Message, int Progress)>();
            var result = new BackupRestoreService(() => session).BackupAsync("BH", Path.Combine(root, "backup-progress"),
                new InlineProgress<(string Message, int Progress)>(reports.Add), _ => { }, default).GetAwaiter().GetResult();
            Check(reports.Select(x => x.Progress).SequenceEqual(new[] { 0, 47, 95, 95, 100 }));
            Check(reports[1].Message.Contains($"{BackupRestoreService.FlashSize / 2:N0}") &&
                reports[2].Message.Contains($"{BackupRestoreService.FlashSize:N0}"));
            var metadata = System.Text.Json.JsonSerializer.Deserialize<BackupMetadata>(File.ReadAllText(result.MetadataPath))!;
            Check(metadata.DevicePath == session.DevicePath && result.DevicePath == session.DevicePath);
            Check(metadata.RoleEvidence.Contains("not verified") && result.Elapsed >= TimeSpan.Zero);
            Check(File.ReadAllBytes(result.BinPath).SequenceEqual(session.Original));
        });
        test("backup cancellation after read never reports success or writes a snapshot", () => {
            var session = new Session(); using var cancellation = new CancellationTokenSource();
            string folder = Path.Combine(root, "backup-cancel-after-read");
            var reports = new List<int>();
            var cancelProgress = new InlineProgress<(string Message, int Progress)>(p => {
                reports.Add(p.Progress); if (p.Progress == 95) cancellation.Cancel();
            });
            Reject<OperationCanceledException>(() => new BackupRestoreService(() => session)
                .BackupAsync("BH", folder, cancelProgress, _ => { }, cancellation.Token).GetAwaiter().GetResult());
            Check(!reports.Contains(100) && Directory.GetFiles(folder).Length == 0);
            Check(session.Events.SequenceEqual(new[] { "read", "dispose" }));
        });
        test("flash worker progress precedes verified completion", () => {
            var session = new Session();
            var reports = new List<(string Message, int Progress)>();
            new UpdateCoordinator(() => session).FlashAsync(firmware,
                new InlineProgress<(string Message, int Progress)>(reports.Add), _ => { }, default,
                Path.Combine(root, "ordered-flash"), confirmTarget: (_, _) => true,
                roleSignatures: Known(firmware.Target.Id, session.Original)).GetAwaiter().GetResult();
            Check(reports.Select(x => x.Progress).SequenceEqual(new[] { 0, 25, 100, 100, 100 }));
            Check(reports.Last().Message.EndsWith("avvio da confermare.") && !reports.Any(r => r.Message.Contains("completato")));
        });
        // P0-1: role identification from the installed image, after the verified backup and before any erase.
        string other = firmware.Target.Id == "BH" ? "C2" : "BH";
        Task FlashWith(Session s, string folder, IReadOnlyList<RoleSignature>? sigs,
            Func<RoleIdentification, BackupResult, bool>? overrideOk = null) =>
            new UpdateCoordinator(() => s).FlashAsync(firmware, progress, _ => { }, default, folder, null,
                (_, _) => true, sigs, overrideOk);
        test("image recognized as another role refuses flash after backup, even with override", () => {
            var s = new Session(); bool asked = false;
            Reject<InvalidOperationException>(() => FlashWith(s, Path.Combine(root, "cross-flash"), Known(other, s.Original),
                (_, _) => { asked = true; return true; }).GetAwaiter().GetResult());
            Check(!asked && s.Events.SequenceEqual(new[] { "read", "dispose" }));
            Check(Directory.GetFiles(Path.Combine(root, "cross-flash"), "*.bin").Length == 1);
        });
        test("unrecognized image without override refuses flash and keeps the verified backup", () => {
            var s = new Session();
            Reject<OperationCanceledException>(() => FlashWith(s, Path.Combine(root, "unknown-image"), null).GetAwaiter().GetResult());
            Check(s.Events.SequenceEqual(new[] { "read", "dispose" }));
            Check(Directory.GetFiles(Path.Combine(root, "unknown-image"), "*.bin").Length == 1);
        });
        test("unrecognized image flashes only after explicit override with a verified backup", () => {
            var s = new Session(); RoleIdentification? seen = null; BackupResult? backup = null;
            FlashWith(s, Path.Combine(root, "override"), null, (id, b) => { seen = id; backup = b; return true; })
                .GetAwaiter().GetResult();
            Check(seen!.Status == RoleMatchStatus.Unrecognized && File.ReadAllBytes(backup!.BinPath).SequenceEqual(s.Original));
            Check(s.Events.SequenceEqual(new[] { "read", "flash", "leave", "dispose" }));
        });
        test("declined override refuses flash", () => {
            var s = new Session();
            Reject<OperationCanceledException>(() => FlashWith(s, Path.Combine(root, "override-declined"), null, (_, _) => false)
                .GetAwaiter().GetResult());
            Check(!s.Events.Contains("flash"));
        });
        test("image matching two roles is ambiguous and needs override", () => {
            var s = new Session(); RoleMatchStatus? status = null;
            var both = Known(firmware.Target.Id, s.Original).Concat(Known(other, s.Original)).ToArray();
            Reject<OperationCanceledException>(() => FlashWith(s, Path.Combine(root, "ambiguous"), both,
                (id, _) => { status = id.Status; return false; }).GetAwaiter().GetResult());
            Check(status == RoleMatchStatus.Ambiguous && !s.Events.Contains("flash"));
        });
        test("restore onto an image of another role is refused before erase", () => {
            var backup = BackupRestoreService.SaveSnapshot("BH", Path.Combine(root, "restore-cross-input"), Bootable());
            var s = new Session();
            Reject<InvalidOperationException>(() => new BackupRestoreService(() => s).RestoreAsync("BH", backup.BinPath, progress,
                _ => { }, default, backup.Sha256, Path.Combine(root, "restore-cross"), null, (_, _) => true,
                Known("C2", s.Original), (_, _) => true).GetAwaiter().GetResult());
            Check(s.Events.SequenceEqual(new[] { "read", "dispose" }));
        });
        test("exact ARX release bytes identify the role; one changed byte does not", () => {
            byte[] flash = Enumerable.Repeat((byte)0xFF, BackupRestoreService.FlashSize).ToArray();
            foreach (var pair in firmware.Image.Bytes)
                flash[pair.Key - BackupRestoreService.FlashStart] = pair.Value;
            var sig = new RoleSignature[] { new HexRoleSignature(firmware.Target.Id, "ARX test release", firmware.Image) };
            var id = RoleIdentifier.Identify(flash, sig);
            Check(id.Status == RoleMatchStatus.Recognized && id.Role == firmware.Target.Id);
            uint first = firmware.Image.Bytes.Keys.First();
            flash[first - BackupRestoreService.FlashStart] ^= 0x01;
            Check(RoleIdentifier.Identify(flash, sig).Status == RoleMatchStatus.Unrecognized);
        });
        test("region signature ignores persistent pages and covers the whole role application area", () => {
            byte[] flash = Enumerable.Repeat((byte)0x5A, BackupRestoreService.FlashSize).ToArray();
            var sig = Known("C1", flash);
            flash[0x1F800] ^= 0xFF; // settings page changes with use
            Check(RoleIdentifier.Identify(flash, sig).Role == "C1");
            flash[0x17FFF] ^= 0xFF; // last application byte of C1
            Check(RoleIdentifier.Identify(flash, sig).Status == RoleMatchStatus.Unrecognized);
        });
        // P0-4: restore edge cases, all refused before the device is opened unless stated.
        void RefusedBeforeOpen(string name, byte[] image, string role = "BH", string savedRole = "BH")
        {
            var backup = BackupRestoreService.SaveSnapshot(savedRole, Path.Combine(root, name), image);
            bool opened = false;
            Reject<InvalidDataException>(() => new BackupRestoreService(() => { opened = true; return new Session(); })
                .RestoreAsync(role, backup.BinPath, progress, _ => { }, default, backup.Sha256, Path.Combine(root, name + "-pre"),
                    null, (_, _) => true).GetAwaiter().GetResult());
            Check(!opened);
        }
        test("restore refuses blank 0xFF snapshot before device access", () =>
            RefusedBeforeOpen("restore-blank", Enumerable.Repeat((byte)0xFF, BackupRestoreService.FlashSize).ToArray()));
        test("restore refuses zeroed snapshot before device access", () =>
            RefusedBeforeOpen("restore-zero", new byte[BackupRestoreService.FlashSize]));
        test("restore refuses stack pointer outside RAM or ARM-mode reset vector", () => {
            byte[] badSp = Bootable(); BitConverter.GetBytes(0x20004004u).CopyTo(badSp, 0);
            RefusedBeforeOpen("restore-bad-sp", badSp);
            byte[] armReset = Bootable(); BitConverter.GetBytes(0x080000C0u).CopyTo(armReset, 4);
            RefusedBeforeOpen("restore-arm-reset", armReset);
            byte[] outside = Bootable(); BitConverter.GetBytes(0x08020001u).CopyTo(outside, 4);
            RefusedBeforeOpen("restore-reset-outside", outside);
        });
        test("restore of a BH backup selected as C1 is refused before device access", () =>
            RefusedBeforeOpen("restore-wrong-role", Bootable(), role: "C1", savedRole: "BH"));
        test("restore refuses truncated or extended file even with matching metadata", () => {
            var backup = BackupRestoreService.SaveSnapshot("BH", Path.Combine(root, "restore-truncated"), Bootable());
            byte[] bytes = File.ReadAllBytes(backup.BinPath);
            foreach (byte[] changed in new[] { bytes[..^1], bytes.Concat(new byte[] { 0 }).ToArray() })
            {
                File.WriteAllBytes(backup.BinPath, changed); bool opened = false;
                Reject<InvalidDataException>(() => new BackupRestoreService(() => { opened = true; return new Session(); })
                    .RestoreAsync("BH", backup.BinPath, progress, _ => { }, default, backup.Sha256, null, null, (_, _) => true)
                    .GetAwaiter().GetResult());
                Check(!opened);
            }
        });
        test("write failure during restore keeps the safety backup and never leaves DFU", () => {
            var backup = BackupRestoreService.SaveSnapshot("BH", Path.Combine(root, "restore-write-fail-input"), Bootable());
            var s = new Session { WriteError = true }; BackupResult? saved = null;
            Reject<IOException>(() => new BackupRestoreService(() => s).RestoreAsync("BH", backup.BinPath, progress, _ => { },
                default, backup.Sha256, Path.Combine(root, "restore-write-fail"), b => saved = b, (_, _) => true,
                Known("BH", s.Original)).GetAwaiter().GetResult());
            Check(saved is not null && File.ReadAllBytes(saved.BinPath).SequenceEqual(s.Original));
            Check(s.Events.SequenceEqual(new[] { "read", "restore", "dispose" }));
        });
        test("write failure during flash keeps the safety backup and never leaves DFU", () => {
            var s = new Session { WriteError = true }; BackupResult? saved = null;
            Reject<IOException>(() => new UpdateCoordinator(() => s).FlashAsync(firmware, progress, _ => { }, default,
                Path.Combine(root, "flash-write-fail"), b => saved = b, (_, _) => true, Known(firmware.Target.Id, s.Original))
                .GetAwaiter().GetResult());
            Check(saved is not null && File.ReadAllBytes(saved.BinPath).SequenceEqual(s.Original));
            Check(s.Events.SequenceEqual(new[] { "read", "flash", "dispose" }));
        });
        // P1-3: a verified write is reported as started only when the module is observed.
        DateTime clock = new(2026, 1, 1);
        FlashOutcome FlashObserved(Session s, IBootProbe? probe, string? version = "1.0.0-test") =>
            new UpdateCoordinator(() => s, probe, () => clock, (d, _) => clock += d)
                .FlashAsync(firmware, progress, _ => { }, default, Path.Combine(root, "boot-" + Guid.NewGuid().ToString("N")),
                    null, (_, _) => true, Known(firmware.Target.Id, s.Original), null, version).GetAwaiter().GetResult();
        test("boot confirmed only when the role volume reports the expected version", () => {
            var probe = new Probe(new BootObservation(true, null), new BootObservation(false, null),
                new BootObservation(false, "ALFARACEX V.1.0.0-test\r\n"));
            var outcome = FlashObserved(new Session(), probe);
            Check(outcome.Boot == BootState.Confirmed && outcome.ReadVersion == "1.0.0-test" && probe.Roles.All(r => r == firmware.Target.Id));
        });
        test("DFU gone without ARX volume is not a confirmed boot", () => {
            var outcome = FlashObserved(new Session(), new Probe(new BootObservation(false, null)));
            Check(outcome.Boot == BootState.DfuExitedOnly && !outcome.BootConfirmed && outcome.Detail.Contains("non confermato"));
        });
        test("device still in DFU after timeout is not confirmed", () => {
            var probe = new Probe(new BootObservation(true, null));
            DateTime start = clock;
            var outcome = FlashObserved(new Session(), probe);
            Check(outcome.Boot == BootState.NotConfirmed && clock - start >= BootConfirmation.DefaultTimeout);
            Check(probe.Calls >= 2 && probe.Paths.All(p => p == "test-only-dfu-session"));
        });
        test("other version on the role volume is reported as mismatch", () => {
            var outcome = FlashObserved(new Session(), new Probe(new BootObservation(false, "ALFARACEX V.1.0.0-rc4\r\n")));
            Check(outcome.Boot == BootState.VersionMismatch && outcome.ReadVersion == "1.0.0-rc4");
        });
        test("unanswered DFU leave is reported and still probed", () => {
            var s = new Session { LeaveError = true };
            var outcome = FlashObserved(s, new Probe(new BootObservation(true, null)));
            Check(outcome.Boot == BootState.NotConfirmed && outcome.Detail.Contains("senza risposta"));
            Check(s.Events.SequenceEqual(new[] { "read", "flash", "leave", "dispose" }));
        });
        test("probe errors count as not observed, never as success", () => {
            var outcome = FlashObserved(new Session(), new Probe(throwing: true));
            Check(outcome.Boot == BootState.NotConfirmed);
        });
        test("version parser accepts only the firmware VERSION.TXT format", () => {
            Check(BootConfirmation.ParseVersion("ALFARACEX V.1.0.0-rc5\r\n") == "1.0.0-rc5");
            Check(BootConfirmation.ParseVersion("ALFARACEX V.") is null && BootConfirmation.ParseVersion("BACCABLE V.3.2.4") is null);
            Check(BootConfirmation.ParseVersion(null) is null);
        });
        test("device handle is closed before the boot probe runs", () => {
            var s = new Session(); bool closedFirst = false;
            FlashObserved(s, new Probe(new BootObservation(false, null)) { OnObserve = () => closedFirst = s.Events.Last() == "dispose" });
            Check(closedFirst);
        });
        test("golden references sign only catalogued images with matching hash and role", () => {
            string dir = Path.Combine(root, "golden"); Directory.CreateDirectory(dir);
            byte[] c1 = Enumerable.Repeat((byte)0x11, BackupRestoreService.FlashSize).ToArray();
            byte[] bh = Enumerable.Repeat((byte)0x22, BackupRestoreService.FlashSize).ToArray();
            var b1 = BackupRestoreService.SaveSnapshot("C1", dir, c1);
            var b2 = BackupRestoreService.SaveSnapshot("BH", dir, bh);
            string json = Path.Combine(dir, "golden-references.json");
            File.WriteAllText(json, "{\"references\":[" +
                $"{{\"role\":\"C1\",\"imageSha256\":\"{b1.Sha256}\"}}," +
                $"{{\"role\":\"C2\",\"imageSha256\":\"{b2.Sha256}\"}}," +   // hash catalogued as BH: conflict
                $"{{\"role\":\"BH\",\"imageSha256\":\"{new string('b', 64)}\"}}]}}"); // not imported
            var logs = new List<string>();
            var catalog = new[] { (b1.Role, b1.Sha256, b1.BinPath), (b2.Role, b2.Sha256, b2.BinPath) };
            var sigs = GoldenReferenceSignatures.Load(json, catalog, logs.Add);
            Check(sigs.Count == 1 && sigs[0].Role == "C1" && sigs[0].Matches(c1) && !sigs[0].Matches(bh));
            Check(logs.Count == 2);
            File.WriteAllBytes(b1.BinPath, bh); // catalogued file altered after import
            Check(GoldenReferenceSignatures.Load(json, catalog, _ => { }).Count == 0);
            Check(GoldenReferenceSignatures.Load(Path.Combine(dir, "missing.json"), catalog, _ => { }).Count == 0);
        });
    }

    private sealed class Session : IDfuDevice
    {
        public string DevicePath => "test-only-dfu-session";
        public readonly List<string> Events = [];
        public readonly byte[] Original = Enumerable.Repeat((byte)0xA5, BackupRestoreService.FlashSize).ToArray();
        public bool ReadError { get; init; }
        public bool WriteError { get; init; }
        public bool LeaveError { get; init; }
        public byte[] ReadMemory(uint address, int length, IProgress<int>? progress, CancellationToken ct, Action<int>? bytesRead = null)
        {
            Events.Add("read");
            if (ReadError) throw new IOException("test read failure");
            ct.ThrowIfCancellationRequested();
            bytesRead?.Invoke(length / 2);
            bytesRead?.Invoke(length);
            return Original.ToArray();
        }
        public void ProgramAndVerify(IntelHexImage image, uint pageSize, IProgress<int>? progress, Action<string>? log, CancellationToken ct)
        {
            Events.Add("flash");
            if (WriteError) throw new IOException("test write failure");
            progress?.Report(25); progress?.Report(100);
        }
        public void ProgramRawAndVerify(uint address, byte[] data, uint pageSize, IProgress<int>? progress, Action<string>? log, CancellationToken ct)
        {
            Events.Add("restore");
            if (WriteError) throw new IOException("test write failure");
        }
        public void Leave(uint address)
        {
            Events.Add("leave");
            if (LeaveError) throw new IOException("test leave failure");
        }
        public void Dispose() => Events.Add("dispose");
    }

    // Returns the scripted observations in order, then repeats the last one.
    private sealed class Probe(params BootObservation[] script) : IBootProbe
    {
        private readonly bool _throwing;
        public Probe(bool throwing) : this() => _throwing = throwing;
        public int Calls { get; private set; }
        public List<string> Roles { get; } = [];
        public List<string> Paths { get; } = [];
        public Action? OnObserve { get; init; }
        public BootObservation Observe(string role, string dfuDevicePath)
        {
            OnObserve?.Invoke();
            Roles.Add(role); Paths.Add(dfuDevicePath);
            if (_throwing) { Calls++; throw new IOException("test probe failure"); }
            return script[Math.Min(Calls++, script.Length - 1)];
        }
    }
}
