namespace AlfaRaceX.Updater;

// Hard flash map of the deployed modules, independent of manifest contents.
// Firmware updates may erase only application pages: C1 below 0x08018000, C2/BH below
// 0x0800F000 (legacy FAT at 0x08010000, persistent pages 0x0801E000-0x0801FFFF).
// Erase is always a 5-byte ST DfuSe page erase; the 1-byte mass erase is never built.
internal static class FlashMap
{
    public const uint FlashStart = 0x08000000;
    public const uint FlashEndExclusive = 0x08020000;
    public const uint PageSize = 2048;

    public static uint ApplicationLimitExclusive(string role) => role switch
    {
        "C1" => 0x08018000,
        "C2" or "BH" => 0x0800F000,
        _ => throw new ArgumentException("Ruolo modulo non valido.", nameof(role)),
    };

    public static void AssertUpdatePages(string role, IEnumerable<uint> pages)
    {
        uint limit = ApplicationLimitExclusive(role);
        foreach (uint page in pages)
        {
            if (page < FlashStart || page % PageSize != 0 || page + PageSize > limit)
                throw new InvalidOperationException(
                    $"Scrittura bloccata: la pagina 0x{page:X8} è fuori dall'area applicativa {role} (limite 0x{limit:X8}).");
        }
    }

    public static byte[] PageEraseCommand(uint address)
    {
        if (address < FlashStart || address >= FlashEndExclusive || address % PageSize != 0)
            throw new ArgumentOutOfRangeException(nameof(address), $"Indirizzo di cancellazione non valido: 0x{address:X8}.");
        return
        [
            0x41,
            (byte)(address & 0xFF),
            (byte)((address >> 8) & 0xFF),
            (byte)((address >> 16) & 0xFF),
            (byte)((address >> 24) & 0xFF),
        ];
    }
}
