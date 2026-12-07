using ByodKioskBrowser.Services;
using Xunit;

namespace ByodKioskBrowser.Tests;

public class SqlScriptSplitterTests
{
    [Fact]
    public void Split_SemicolonSeparated_ReturnsEachStatement()
    {
        var s = new SqlScriptSplitter();
        Assert.Equal(new[] { "SELECT 1", "SELECT 2" }, s.Split("SELECT 1; SELECT 2;"));
    }

    [Fact]
    public void Split_TrailingStatementWithoutDelimiter_IsReturned()
    {
        var s = new SqlScriptSplitter();
        Assert.Equal(new[] { "SELECT 1", "SELECT 2" }, s.Split("SELECT 1;\nSELECT 2"));
    }

    [Theory]
    [InlineData("SELECT 'a;b';", "SELECT 'a;b'")]
    [InlineData("SELECT \"a;b\";", "SELECT \"a;b\"")]
    [InlineData("SELECT * FROM `we;ird`;", "SELECT * FROM `we;ird`")]
    [InlineData("SELECT 'it''s;';", "SELECT 'it''s;'")]
    [InlineData("SELECT 'back\\';slash';", "SELECT 'back\\';slash'")]
    public void Split_DelimiterInsideQuotes_IsIgnored(string script, string expected)
    {
        Assert.Equal(new[] { expected }, new SqlScriptSplitter().Split(script));
    }

    [Fact]
    public void Split_Comments_DelimiterInsideIgnoredAndCommentOnlyChunksDropped()
    {
        var s = new SqlScriptSplitter();
        var result = s.Split("-- a; b\nSELECT 1; # x; y\n/* c; d */ SELECT 2;\n-- only comment\n");
        Assert.Equal(2, result.Count);
        Assert.EndsWith("SELECT 1", result[0]);
        Assert.Contains("SELECT 2", result[1]);
    }

    [Fact]
    public void Split_DoubleDashWithoutSpace_IsNotAComment()
    {
        // MySQL：-- 後面要接空白才是註解；1--1 是運算式
        Assert.Equal(new[] { "SELECT 1--1" }, new SqlScriptSplitter().Split("SELECT 1--1;"));
    }

    [Fact]
    public void Split_PhpMyAdminDump_KeepsConditionalCommentsAndBackticks()
    {
        const string dump = """
            -- phpMyAdmin SQL Dump
            SET SQL_MODE = "NO_AUTO_VALUE_ON_ZERO";
            /*!40101 SET NAMES utf8mb4 */;

            CREATE TABLE `order` (
              `Order_ID` int(4) DEFAULT NULL,
              `Order_Date` varchar(10) DEFAULT NULL
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8;

            INSERT INTO `order` (`Order_ID`, `Order_Date`) VALUES
            (1001, '2006/10/21'),
            (1002, '2006/10/21');
            """;
        var result = new SqlScriptSplitter().Split(dump);
        Assert.Equal(4, result.Count);
        Assert.Contains("SET SQL_MODE", result[0]);
        Assert.Equal("/*!40101 SET NAMES utf8mb4 */", result[1]);
        Assert.StartsWith("CREATE TABLE `order`", result[2]);
        Assert.EndsWith("(1002, '2006/10/21')", result[3]);
    }

    [Fact]
    public void Split_DelimiterCommand_ChangesDelimiterAndPersists()
    {
        var s = new SqlScriptSplitter();
        var result = s.Split("""
            DELIMITER //
            CREATE PROCEDURE p() BEGIN SELECT 1; SELECT 2; END //
            DELIMITER ;
            CALL p();
            """);
        Assert.Equal(2, result.Count);
        Assert.Equal("CREATE PROCEDURE p() BEGIN SELECT 1; SELECT 2; END", result[0]);
        Assert.Equal("CALL p()", result[1]);
        Assert.Equal(";", s.Delimiter);

        // 只換分隔符號、不還原 → 下一次輸入沿用（與 mysql 命令列相同）
        s.Split("DELIMITER $$\n");
        Assert.Equal("$$", s.Delimiter);
        Assert.Equal(new[] { "SELECT 1; SELECT 2" }, s.Split("SELECT 1; SELECT 2 $$"));
    }

    [Fact]
    public void Split_BackslashG_EndsStatement()
    {
        Assert.Equal(new[] { "SELECT 1", "SELECT 2" }, new SqlScriptSplitter().Split("SELECT 1\\G SELECT 2\\g"));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("  \n ", false)]
    [InlineData("-- only", false)]
    [InlineData("/* only */", false)]
    [InlineData("/*!40101 SET NAMES utf8 */", true)]
    [InlineData("-- c\nSELECT 1", true)]
    public void HasContent_DetectsExecutableText(string statement, bool expected)
    {
        Assert.Equal(expected, SqlScriptSplitter.HasContent(statement));
    }
}
