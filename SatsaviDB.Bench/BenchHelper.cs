using SatsaviDB;

namespace SatsaviDB.Bench;

internal static class BenchHelper
{
    public static SatsaviConnection OpenMemory()
    {
        var conn = new SatsaviConnection(":memory:");
        conn.Open();
        return conn;
    }

    public static void Exec(SatsaviConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
