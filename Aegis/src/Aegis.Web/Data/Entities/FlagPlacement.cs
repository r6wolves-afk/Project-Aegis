namespace Aegis.Web.Data.Entities;

// The Monitor's record of where a flag was planted on the target.
// Red and Blue never read this table; it is the answer key.
public class FlagPlacement
{
    public int Id { get; set; }
    public int FlagId { get; set; }
    public string DatabaseName { get; set; } = "";
    public string TableName { get; set; } = "";
    public long RowId { get; set; }
    // DateTime (not DateTimeOffset) because SQLite cannot sort DateTimeOffset columns.
    public DateTime PlacedAt { get; set; }
}
