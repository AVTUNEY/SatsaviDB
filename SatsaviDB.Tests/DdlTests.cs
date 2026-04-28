using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public class DdlTests
{
    [Fact]
    public void CreateTable()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE users (id INTEGER, name TEXT, age INTEGER)");
        var cols = DbHelper.Column(conn, "PRAGMA table_info(users)", col: 1);
        Assert.Equal(3, cols.Count);
    }

    [Fact]
    public void AlterTableRename()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE users (id INTEGER, name TEXT)");
        DbHelper.Exec(conn, "ALTER TABLE users RENAME TO people");
        DbHelper.Exec(conn, "ALTER TABLE people RENAME TO users");
        var cols = DbHelper.Column(conn, "PRAGMA table_info(users)", col: 1);
        Assert.NotEmpty(cols);
    }
}
