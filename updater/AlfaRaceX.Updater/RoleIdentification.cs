using System.Security.Cryptography;

namespace AlfaRaceX.Updater;

// Identifies the module role from the Flash image read through DFU, before any erase.
// The DFU VID/PID and USB serial do not distinguish C1, C2 and BH, so only the
// installed bytes can. A match is evidence for "this image is installed", not for
// the physical wiring of the board; it complements, and never replaces, the
// operator's manual confirmation.
internal enum RoleMatchStatus { Recognized, Unrecognized, Ambiguous }

internal sealed record RoleIdentification(
    RoleMatchStatus Status,
    string? Role,
    IReadOnlyList<string> Evidence)
{
    public string Describe() => Status switch
    {
        RoleMatchStatus.Recognized => $"riconosciuto come {Role} ({string.Join("; ", Evidence)})",
        RoleMatchStatus.Ambiguous => $"ambiguo: corrisponde a più ruoli ({string.Join("; ", Evidence)})",
        _ => "non riconosciuto: nessuna firma nota corrisponde all'immagine installata",
    };
}

internal abstract record RoleSignature(string Role, string Source)
{
    public abstract bool Matches(byte[] flash);
}

// Exact bytes of a verified ARX release image for one role (from the SHA-256 checked manifest).
internal sealed record HexRoleSignature(string Role, string Source, IntelHexImage Image)
    : RoleSignature(Role, Source)
{
    public override bool Matches(byte[] flash)
    {
        if (Image.Bytes.Count == 0) return false;
        foreach (var pair in Image.Bytes)
        {
            long offset = (long)pair.Key - BackupRestoreService.FlashStart;
            if (offset < 0 || offset >= flash.Length || flash[offset] != pair.Value) return false;
        }
        return true;
    }
}

// SHA-256 of a role's application region taken from a reference image (for example the
// owner's original firmware). Persistent pages are excluded because they change with use.
internal sealed record RegionRoleSignature(string Role, string Source, string ApplicationSha256)
    : RoleSignature(Role, Source)
{
    public override bool Matches(byte[] flash)
    {
        int length = RoleIdentifier.ApplicationLength(Role);
        if (flash.Length < length) return false;
        string hash = Convert.ToHexString(SHA256.HashData(flash.AsSpan(0, length))).ToLowerInvariant();
        return string.Equals(hash, ApplicationSha256, StringComparison.OrdinalIgnoreCase);
    }
}

internal static class RoleIdentifier
{
    // Application regions of the existing linker map; the same limits ManifestClient enforces.
    public static int ApplicationLength(string role) => role switch
    {
        "C1" => 0x18000,
        "C2" or "BH" => 0xF000,
        _ => throw new ArgumentException("Ruolo modulo non valido.", nameof(role)),
    };

    public static string ApplicationSha256(string role, byte[] flash)
    {
        int length = ApplicationLength(role);
        if (flash.Length < length) throw new InvalidDataException("Immagine più corta dell'area applicativa.");
        return Convert.ToHexString(SHA256.HashData(flash.AsSpan(0, length))).ToLowerInvariant();
    }

    public static RoleIdentification Identify(byte[] flash, IEnumerable<RoleSignature>? signatures)
    {
        ArgumentNullException.ThrowIfNull(flash);
        var matches = (signatures ?? []).Where(s => s.Matches(flash)).ToList();
        var roles = matches.Select(s => s.Role).Distinct(StringComparer.Ordinal).ToList();
        var evidence = matches.Select(s => $"{s.Role}: {s.Source}").ToList();
        return roles.Count switch
        {
            0 => new RoleIdentification(RoleMatchStatus.Unrecognized, null, evidence),
            1 => new RoleIdentification(RoleMatchStatus.Recognized, roles[0], evidence),
            _ => new RoleIdentification(RoleMatchStatus.Ambiguous, null, evidence),
        };
    }

    // Gate between the verified safety backup and the first erase.
    // Recognized as another role: always refused. Unrecognized or ambiguous: refused unless
    // the operator explicitly confirms again, after the safety backup has been verified.
    public static RoleIdentification Enforce(
        string targetRole,
        byte[] flash,
        IEnumerable<RoleSignature>? signatures,
        BackupResult verifiedBackup,
        Func<RoleIdentification, BackupResult, bool>? confirmOverride,
        Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(verifiedBackup);
        RoleIdentification id = Identify(flash, signatures);
        log($"Identificazione immagine installata: {id.Describe()}.");
        if (id.Status == RoleMatchStatus.Recognized)
        {
            if (!string.Equals(id.Role, targetRole, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Scrittura DFU bloccata: il dispositivo contiene un'immagine {id.Role}, non {targetRole}. " +
                    "Possibile cross-flash; nessuna pagina è stata cancellata.");
            return id;
        }
        if (confirmOverride is null || !confirmOverride(id, verifiedBackup))
            throw new OperationCanceledException(
                $"Scrittura DFU annullata: ruolo {targetRole} non verificato sull'immagine installata ({id.Describe()}).");
        log($"Override operatore: scrittura {targetRole} su immagine {id.Status}; backup verificato {verifiedBackup.BinPath} ({verifiedBackup.Sha256}).");
        return id;
    }
}

// Owner-maintained list of original (golden) images, kept outside the repository:
// {"references":[{"role":"C1","imageSha256":"<64 hex>"}, ...]}
// A reference becomes a signature only when a catalogued backup has both the same
// full-image SHA-256 and the same role; the signature is the application-region hash.
internal static class GoldenReferenceSignatures
{
    private sealed record Entry(string? Role, string? ImageSha256);
    private sealed record Document(List<Entry>? References);

    public static IReadOnlyList<RoleSignature> Load(
        string jsonPath,
        IEnumerable<(string Role, string Sha256, string BinPath)> catalog,
        Action<string> log)
    {
        var result = new List<RoleSignature>();
        if (!File.Exists(jsonPath)) return result;
        Document? doc;
        try
        {
            doc = System.Text.Json.JsonSerializer.Deserialize<Document>(File.ReadAllText(jsonPath),
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (System.Text.Json.JsonException)
        {
            log("Riferimenti golden ignorati: JSON non valido.");
            return result;
        }
        var entries = catalog.ToList();
        foreach (Entry e in doc?.References ?? [])
        {
            string role = (e.Role ?? "").Trim().ToUpperInvariant();
            string sha = (e.ImageSha256 ?? "").Trim().ToLowerInvariant();
            if (role is not ("C1" or "C2" or "BH") ||
                !System.Text.RegularExpressions.Regex.IsMatch(sha, @"\A[0-9a-f]{64}\z"))
            {
                log("Riferimento golden ignorato: ruolo o SHA-256 non validi.");
                continue;
            }
            var sameHash = entries.Where(c => string.Equals(c.Sha256, sha, StringComparison.OrdinalIgnoreCase)).ToList();
            if (sameHash.Any(c => !string.Equals(c.Role, role, StringComparison.OrdinalIgnoreCase)))
            {
                log($"Riferimento golden {role} ignorato: lo stesso hash è catalogato con un altro ruolo.");
                continue;
            }
            var match = sameHash.FirstOrDefault(c => File.Exists(c.BinPath));
            if (match.BinPath is null)
            {
                log($"Riferimento golden {role} non utilizzabile: importare prima il dump originale corrispondente.");
                continue;
            }
            byte[] data = File.ReadAllBytes(match.BinPath);
            string actual = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            if (data.Length != BackupRestoreService.FlashSize || actual != sha)
            {
                log($"Riferimento golden {role} ignorato: il file catalogato non corrisponde all'hash dichiarato.");
                continue;
            }
            result.Add(new RegionRoleSignature(role, $"originale golden {sha[..8]}", RoleIdentifier.ApplicationSha256(role, data)));
        }
        return result;
    }
}
