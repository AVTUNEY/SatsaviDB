using System;
using System.Collections.Generic;
using System.IO;
using Xunit;
using SatsaviDB;
using SatsaviDB.Compiler;
using SatsaviDB.Utils.Caching;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class TokenizerStringInterningIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public TokenizerStringInterningIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _db = OpenFile(Path.Combine(_tempDir, "test.db"));
    }

    public void Dispose()
    {
        try { _db?.Dispose(); } catch { }
        try { DeleteDirectoryRecursive(_tempDir); } catch { }
    }
    [Fact]
    public void Tokenizer_WithoutPool_TokenizesNormally()
    {
        string sql = "SELECT * FROM table WHERE id = 1";
        var tokenizer = new Tokenizer(sql);
        
        var tokens = new List<Token>();
        while (true)
        {
            var token = tokenizer.Next();
            if (token.Type == TokenType.Eof) break;
            tokens.Add(token);
        }
        
        Assert.True(tokens.Count > 0);
        Assert.Equal(TokenType.Select, tokens[0].Type);
    }

    [Fact]
    public void Tokenizer_WithPool_InternsIdentifiers()
    {
        var pool = new StringInterningPool();
        string sql = "SELECT col1, col1 FROM table";
        var tokenizer = new Tokenizer(sql, pool);
        
        var id1 = tokenizer.Next(); // SELECT
        var id2 = tokenizer.Next(); // col1 (first)
        tokenizer.Next(); // COMMA
        var id3 = tokenizer.Next(); // col1 (second)
        
        // Both col1 tokens should have same reference
        Assert.Same(id2.Value, id3.Value);
    }

    [Fact]
    public void Tokenizer_WithPool_WarmsKeywords()
    {
        var pool = new StringInterningPool();
        string sql = "SELECT FROM WHERE";
        var tokenizer = new Tokenizer(sql, pool);
        
        tokenizer.Next(); // SELECT
        tokenizer.Next(); // FROM
        tokenizer.Next(); // WHERE
        
        var (count, _) = pool.GetStats();
        // Pool should still have pre-warmed keywords
        Assert.True(count > 20);
    }

    [Fact]
    public void Tokenizer_WithPool_AllowsNullPool()
    {
        // Null pool should work fine (just no interning)
        string sql = "SELECT * FROM test";
        var tokenizer = new Tokenizer(sql, null);
        
        var token1 = tokenizer.Next();
        Assert.Equal(TokenType.Select, token1.Type);
    }

    [Fact]
    public void Tokenizer_WithPool_DuplicateQueryBenefits()
    {
        var pool = new StringInterningPool();
        
        // Parse same query twice with same pool
        string sql1 = "SELECT name, email, age FROM users WHERE active = 1";
        var tok1 = new Tokenizer(sql1, pool);
        var tokens1 = new List<string>();
        while (true)
        {
            var t = tok1.Next();
            if (t.Type == TokenType.Eof) break;
            if (t.Type == TokenType.Id) tokens1.Add(t.Value);
        }
        
        string sql2 = "SELECT name, email, age FROM users WHERE active = 0";
        var tok2 = new Tokenizer(sql2, pool);
        var tokens2 = new List<string>();
        while (true)
        {
            var t = tok2.Next();
            if (t.Type == TokenType.Eof) break;
            if (t.Type == TokenType.Id) tokens2.Add(t.Value);
        }
        
        // Common identifiers should be same reference
        Assert.Same(tokens1[0], tokens2[0]); // "name"
        Assert.Same(tokens1[1], tokens2[1]); // "email"
        Assert.Same(tokens1[2], tokens2[2]); // "age"
        Assert.Same(tokens1[3], tokens2[3]); // "users"
        Assert.Same(tokens1[4], tokens2[4]); // "active"
    }

    [Fact]
    public void Tokenizer_WithPool_PreservesSemantics()
    {
        var pool = new StringInterningPool();
        string sql = "SELECT * FROM users WHERE name = 'John' AND age > 25";
        var tokenizer = new Tokenizer(sql, pool);
        
        // Ensure tokenization is identical whether pool is used or not
        var tokenizer2 = new Tokenizer(sql, null);
        
        while (true)
        {
            var t1 = tokenizer.Next();
            var t2 = tokenizer2.Next();
            
            Assert.Equal(t1.Type, t2.Type);
            if (t1.Type == TokenType.Eof) break;
        }
    }
}
