namespace Aegis.Web.Data.Entities;

// A simple key/value setting stored in aegis.db, such as when the win/loss ratio was last reset.
public class AppSetting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}
