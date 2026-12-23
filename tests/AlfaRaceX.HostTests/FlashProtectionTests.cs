using AlfaRaceX.Updater;

// P0-2: no update path may erase the legacy FAT (0x08010000 on C2/BH) or the persistent
// pages (0x0801E000-0x0801FFFF), and no mass erase command is ever built.
// Host evidence only: proves the commands the software would send, not the device response.
internal static class FlashProtectionTests
{
    public static void Run(Action<string, Action> test, string root)
    {
        void Check(bool value) { if (!value) throw new Exception("Flash protection violated"); }
        void Reject<T>(Action action) where T : Exception
        {
            try { action(); } catch (T) { return; }
            throw new Exception("Unsafe flash operation was not rejected");
        }

        test("erase command is always a 5-byte page erase, never mass erase", () => {
            byte[] cmd = FlashMap.PageEraseCommand(0x0800F800);
            Check(cmd.SequenceEqual(new byte[] { 0x41, 0x00, 0xF8, 0x00, 0x08 }));
            for (uint a = FlashMap.FlashStart; a < FlashMap.FlashEndExclusive; a += FlashMap.PageSize)
                Check(FlashMap.PageEraseCommand(a).Length == 5);
        });
        test("erase command rejects addresses outside flash or unaligned", () => {
            foreach (uint a in new uint[] { 0x07FFF800, 0x08020000, 0x08000001, 0x0801E400, 0x1FFFC800 })
                Reject<ArgumentOutOfRangeException>(() => FlashMap.PageEraseCommand(a));
        });
        test("C2/BH update pages stop below 0x0800F000: FAT and persistent pages protected", () => {
            foreach (string role in new[] { "C2", "BH" })
            {
                FlashMap.AssertUpdatePages(role, new uint[] { 0x08000000, 0x0800E800 });
                foreach (uint p in new uint[] { 0x0800F000, 0x08010000, 0x0801E000, 0x0801E800, 0x0801F000, 0x0801F800 })
                    Reject<InvalidOperationException>(() => FlashMap.AssertUpdatePages(role, new[] { p }));
            }
        });
        test("C1 update pages stop below 0x08018000: persistent pages protected", () => {
            FlashMap.AssertUpdatePages("C1", new uint[] { 0x08000000, 0x08017800 });
            foreach (uint p in new uint[] { 0x08018000, 0x0801E000, 0x0801E800, 0x0801F000, 0x0801F800 })
                Reject<InvalidOperationException>(() => FlashMap.AssertUpdatePages("C1", new[] { p }));
            Reject<ArgumentException>(() => FlashMap.AssertUpdatePages("XX", new uint[] { 0x08000000 }));
        });
        test("hard map agrees with manifest limits and backup application regions", () => {
            foreach (string role in new[] { "C1", "C2", "BH" })
                Check(FlashMap.ApplicationLimitExclusive(role) - FlashMap.FlashStart == (uint)RoleIdentifier.ApplicationLength(role));
            Check(FlashMap.FlashEndExclusive - FlashMap.FlashStart == BackupRestoreService.FlashSize);
        });
        Directory.CreateDirectory(root);
        test("image touching 0x08010000 or settings page never reaches a BH device", () => {
            foreach (uint address in new uint[] { 0x08010000, 0x0801F800 })
            {
                string path = Path.Combine(root, $"bh-{address:X8}.hex");
                File.WriteAllLines(path, new[] { Ext(address >> 16), Data((ushort)(address & 0xFFFF), 0xAA), ":00000001FF" });
                var target = new FirmwareTarget { Id = "BH", Label = "BH", ApplicationStart = 0x08000000,
                    ApplicationLimitExclusive = 0x08020000, Sha256 = new string('a', 64),
                    Url = "https://github.com/AriotaG/AlfaRaceX-Framework/releases/download/x/AlfaRaceX-BH.hex" };
                bool opened = false;
                Reject<InvalidDataException>(() => new UpdateCoordinator(() => { opened = true; throw new IOException("opened"); })
                    .FlashAsync(new PreparedFirmware(target, path, IntelHexImage.Load(path)),
                        new Progress<(string, int)>(), _ => { }, default, confirmTarget: (_, _) => true)
                    .GetAwaiter().GetResult());
                Check(!opened);
            }
        });
    }

    private static string Ext(uint upper) => Record(4, 0, (byte)(upper >> 8), (byte)upper);
    private static string Data(ushort offset, byte value) => Record(0, offset, value);
    private static string Record(byte type, ushort offset, params byte[] data)
    {
        var bytes = new List<byte> { (byte)data.Length, (byte)(offset >> 8), (byte)offset, type };
        bytes.AddRange(data);
        byte sum = (byte)(-bytes.Sum(b => b) & 0xFF);
        bytes.Add(sum);
        return ":" + Convert.ToHexString(bytes.ToArray());
    }
}
