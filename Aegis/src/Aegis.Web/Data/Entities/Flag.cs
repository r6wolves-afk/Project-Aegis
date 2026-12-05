namespace Aegis.Web.Data.Entities;

// A CTF flag. Only a SHA-256 hash of the secret phrase is stored, so the
// platform can VERIFY a submitted phrase but can never read the original back.
// The plaintext will live hidden on the target server for Red to find.
public class Flag
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string PhraseHash { get; set; } = "";  // Hex-encoded SHA-256 of the secret phrase
    public int PointValue { get; set; } = 100;
    public bool IsActive { get; set; } = true;
    // DateTime (not DateTimeOffset) because SQLite cannot sort DateTimeOffset columns.
    public DateTime CreatedAt { get; set; }
}
