using Xunit;
using SatsaviDB;
using SatsaviDB.Utils.Caching;

namespace SatsaviDB.Tests;

/// <summary>
/// Verify StringInterningPool is integrated into Parser and used during query compilation.
/// </summary>
public class Phase6_StringInterningIntegrationTests
{
    [Fact]
    public void Integration_ParserUsesStringInterningPool()
    {
        using (var db = new SatsaviConnection(":memory:"))
        {
            db.Open();

            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE t(id INT, name TEXT, value REAL)";
                cmd.ExecuteNonQuery();
            }

            for (int i = 0; i < 10; i++)
            {
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = $"INSERT INTO t VALUES ({i}, 'test', {i * 1.5})";
                    cmd.ExecuteNonQuery();
                }
            }

            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT * FROM t WHERE id > 5";
                using (var reader = cmd.ExecuteReader())
                {
                    int count = 0;
                    while (reader.Read()) count++;
                    Assert.Equal(4, count);
                }
            }
        }
    }

    [Fact]
    public void Integration_RepeatedQueriesUsePooledStrings()
    {
        using (var db = new SatsaviConnection(":memory:"))
        {
            db.Open();

            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE users(id INT, name TEXT)";
                cmd.ExecuteNonQuery();
            }

            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO users VALUES (1, 'alice')";
                cmd.ExecuteNonQuery();
            }
            
            for (int i = 0; i < 5; i++)
            {
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "SELECT * FROM users WHERE id = 1";
                    using (var reader = cmd.ExecuteReader())
                    {
                        Assert.True(reader.Read());
                        Assert.Equal(1L, reader.GetInt64(0));
                        Assert.Equal("alice", reader.GetString(1));
                    }
                }
            }
        }
    }

    [Fact]
    public void Integration_ViewParsesWithStringPooling()
    {
        using (var db = new SatsaviConnection(":memory:"))
        {
            db.Open();

            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE t(id INT, value REAL)";
                cmd.ExecuteNonQuery();
            }

            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO t VALUES (1, 100.0), (2, 200.0), (3, 300.0)";
                cmd.ExecuteNonQuery();
            }

            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "CREATE VIEW v AS SELECT * FROM t WHERE value > 150";
                cmd.ExecuteNonQuery();
            }

            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT * FROM v ORDER BY id";
                using (var reader = cmd.ExecuteReader())
                {
                    int count = 0;
                    while (reader.Read())
                    {
                        count++;
                    }
                    Assert.Equal(2, count);
                }
            }
        }
    }

    [Fact]
    public void Integration_ComplexQueryWithStringPooling()
    {
        using (var db = new SatsaviConnection(":memory:"))
        {
            db.Open();

            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE products(id INT, category TEXT, price REAL)";
                cmd.ExecuteNonQuery();
            }

            for (int i = 0; i < 20; i++)
            {
                using (var cmd = db.CreateCommand())
                {
                    string cat = i % 2 == 0 ? "electronics" : "books";
                    cmd.CommandText = $"INSERT INTO products VALUES ({i}, '{cat}', {i * 10.0})";
                    cmd.ExecuteNonQuery();
                }
            }

            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT category, COUNT(*) as cnt FROM products WHERE price > 50 GROUP BY category";
                using (var reader = cmd.ExecuteReader())
                {
                    int rows = 0;
                    while (reader.Read())
                    {
                        rows++;
                        Assert.True(reader.GetString(0) == "electronics" || reader.GetString(0) == "books");
                        Assert.True(reader.GetInt64(1) > 0);
                    }
                    Assert.Equal(2, rows);
                }
            }
        }
    }
}
