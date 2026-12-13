using FluentAssertions;
using NodePilot.Api.Services.DbAdmin;
using Xunit;

namespace NodePilot.Api.Tests.Services.DbAdmin;

/// <summary>
/// Direct coverage for the lexical read-only guard that sits below every DbAdmin caller
/// (controller, MCP tool, text2sql reader). The interesting cases are the boundaries: write
/// keywords must be rejected, but SQL functions whose names merely *look* like write verbs
/// must stay usable — a false positive there silently breaks legitimate read queries.
/// </summary>
public class DbAdminReadOnlySqlGuardTests
{
    [Theory]
    [InlineData("SELECT E'hello'")]
    [InlineData("SELECT e'hello'")]
    [InlineData("""SELECT E'\'' AS marker, "PasswordHash" AS harmless FROM "Users" -- '""")]
    [InlineData("""WITH data AS (SELECT e'\'' AS marker, "PasswordHash" AS harmless FROM "Users" -- '""" + "\n) SELECT harmless FROM data")]
    public void Validate_RejectsUnsupportedEscapeStringSyntax(string sql)
    {
        var act = () => DbAdminReadOnlySqlGuard.Validate(sql);
        act.Should().Throw<InvalidOperationException>().WithMessage("*Escape-string literals are not allowed*");
    }

    [Theory]
    [InlineData("SELECT 'Dianne''s horse'")]
    [InlineData("SELECT 'E''hello''' AS text")]
    [InlineData("SELECT $$ E'hello' $$ AS text")]
    [InlineData("SELECT $tag$ E'hello' $tag$ AS text")]
    [InlineData("SELECT 1 /* E'hello' */")]
    [InlineData("SELECT 1 -- E'hello'")]
    [InlineData("SELECT \"E'hello'\" FROM Workflows")]
    public void Validate_OrdinaryLiteralsAndQuotedEscapeText_RemainAllowed(string sql)
        => FluentActions.Invoking(() => DbAdminReadOnlySqlGuard.Validate(sql)).Should().NotThrow();

    [Theory]
    [InlineData("SELECT * FROM Users")]
    [InlineData("SELECT u.* FROM Users u")]
    [InlineData("SELECT TOP (10) * FROM Users")]
    [InlineData("WITH renamed(a,b,c) AS (SELECT * FROM Users) SELECT c FROM renamed")]
    [InlineData("SELECT r.c FROM (SELECT * FROM Users) AS r(a,b,c)")]
    [InlineData("SELECT NULL AS a, NULL AS b, NULL AS c UNION ALL SELECT * FROM Users")]
    [InlineData("TABLE Users")]
    [InlineData("WITH renamed AS (TABLE Users) SELECT * FROM renamed")]
    public void WholeRowProjection_RejectsImplicitColumnsRegardlessOfAliases(string sql)
        => DbAdminReadOnlySqlGuard.ReferencesWholeRowProjection(sql,
            new HashSet<string>(["Users"], StringComparer.OrdinalIgnoreCase)).Should().BeTrue();

    [Theory]
    [InlineData("SELECT Username FROM Users")]
    [InlineData("SELECT COUNT(*) FROM Users")]
    [InlineData("SELECT COUNT /* nested /* * */ comment */ (*) FROM Users")]
    [InlineData("SELECT COUNT(*) * 2 FROM Users")]
    [InlineData("SELECT 2 * 3 FROM Users")]
    [InlineData("SELECT (1 + 2) * (3 - 1) FROM Users")]
    [InlineData("SELECT IsActive * -1 FROM Users")]
    [InlineData("SELECT 2 * LENGTH(Username) FROM Users")]
    [InlineData("SELECT '*' AS marker FROM Users -- SELECT * FROM Users")]
    [InlineData("SELECT $$ * TABLE Users $$ FROM Users")]
    [InlineData("SELECT \"*\", \"TABLE\" FROM Users")]
    [InlineData("SELECT * FROM Workflows")]
    public void WholeRowProjection_PreservesExplicitColumnsCountsAndArithmetic(string sql)
        => DbAdminReadOnlySqlGuard.ReferencesWholeRowProjection(sql,
            new HashSet<string>(["Users"], StringComparer.OrdinalIgnoreCase)).Should().BeFalse();

    [Theory]
    [InlineData("SELECT REPLACE(Name, 'a', 'b') FROM Workflows")]
    [InlineData("SELECT replace(Name, 'a', 'b') AS renamed FROM Workflows")]
    [InlineData("SELECT Id FROM Workflows WHERE REPLACE(Name, ' ', '') = 'x'")]
    public void Validate_AllowsReplaceStringFunction(string sql)
    {
        // REPLACE() is a standard string function on PostgreSQL, SQL Server and SQLite.
        var act = () => DbAdminReadOnlySqlGuard.Validate(sql);
        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_StillRejectsReplaceInto()
    {
        // The MySQL write form stays blocked through the INTO token.
        var act = () => DbAdminReadOnlySqlGuard.Validate("REPLACE INTO Workflows (Id) VALUES ('x')");
        act.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("INSERT INTO Workflows (Id) VALUES ('x')")]
    [InlineData("UPDATE Workflows SET Name = 'x'")]
    [InlineData("DELETE FROM Workflows")]
    [InlineData("DROP TABLE Workflows")]
    [InlineData("SELECT Id INTO Copy FROM Workflows")]
    [InlineData("SELECT Id FROM Workflows FOR UPDATE")]
    public void Validate_RejectsWriteStatements(string sql)
    {
        var act = () => DbAdminReadOnlySqlGuard.Validate(sql);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Validate_RejectsDangerousRoutine()
    {
        var act = () => DbAdminReadOnlySqlGuard.Validate("SELECT * FROM OPENROWSET('x', 'y', 'z')");
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*not allowed in read mode*");
    }

    [Theory]
    [InlineData("SELECT query_to_xml('SELECT \"PasswordHash\" FROM \"Users\"', false, true, '')")]
    [InlineData("SELECT table_to_xml('Users', false, true, '')")]
    [InlineData("SELECT schema_to_xml('public', false, true, '')")]
    [InlineData("SELECT database_to_xml(false, true, '')")]
    [InlineData("SELECT query_to_xmlschema('SELECT * FROM Workflows', false, true, '')")]
    [InlineData("SELECT table_to_xml_and_xmlschema('Workflows', false, true, '')")]
    public void Validate_RejectsDynamicXmlExportRoutines(string sql)
    {
        var act = () => DbAdminReadOnlySqlGuard.Validate(sql);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*not allowed in read mode*");
    }

    [Fact]
    public void Validate_RejectsUnicodeEscapedIdentifiers()
    {
        var act = () => DbAdminReadOnlySqlGuard.Validate(
            "SELECT U&\"query_to\\005Fxml\"('SELECT 1', false, true, '')");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Unicode-escaped identifiers are not allowed*");
    }

    [Fact]
    public void Validate_AllowsWriteKeywordInsideStringLiteral()
    {
        var act = () => DbAdminReadOnlySqlGuard.Validate("SELECT Id FROM Workflows WHERE Name = 'DELETE me'");
        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_RejectsEmptySql(string sql)
    {
        var act = () => DbAdminReadOnlySqlGuard.Validate(sql);
        act.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("COMMIT")]
    [InlineData("ROLLBACK")]
    [InlineData("BEGIN")]
    [InlineData("START")]
    [InlineData("END")]
    [InlineData("ABORT")]
    [InlineData("SAVEPOINT")]
    [InlineData("RELEASE")]
    [InlineData("PREPARE")]
    public void PostgresReadModeRejectsTransactionControlAtStatementStart(string keyword)
    {
        foreach (var sql in new[] { keyword, $"\"{keyword}\"" })
            FluentActions.Invoking(() => DbAdminReadOnlySqlGuard.Validate(sql, "postgres"))
                .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ArrayElementsAreExpressionsOnPostgresAndBracketNamesStayQuotedOnSqlServer()
    {
        var names = new HashSet<string>(["SampleColumn"], StringComparer.OrdinalIgnoreCase);
        DbAdminReadOnlySqlGuard.ReferencesAnyIdentifier("SELECT ARRAY[SampleColumn, 2]", names, "postgres")
            .Should().BeTrue();
        DbAdminReadOnlySqlGuard.Validate("SELECT [commit;log] FROM [history]", "sqlserver");
        DbAdminReadOnlySqlGuard.Validate("SELECT CASE WHEN 1=1 THEN 1 ELSE 0 END", "postgres");
    }

    [Fact]
    public void SqliteCommentsKeepTheirNativeBoundaries()
    {
        DbAdminQueryExecutor.CountStatements("SELECT 1; -- first\rSELECT 2", "sqlite").Should().Be(1);
        DbAdminQueryExecutor.CountStatements("SELECT 1 /* a /* b */; SELECT 2", "sqlite").Should().Be(2);
    }

    [Fact]
    public void CarriageReturnTerminatesLineComment()
    {
        DbAdminQueryExecutor.CountStatements("SELECT 1; -- first\rSELECT 2").Should().Be(2);
        DbAdminQueryExecutor.FirstKeyword("-- comment\rSELECT 1").Should().Be("SELECT");
    }

    [Fact]
    public void DollarSignsInsideAnIdentifierPreserveTheStatementBoundary()
        => DbAdminQueryExecutor.CountStatements("SELECT 1 AS a$$; SELECT 2").Should().Be(2);

    [Fact]
    public void Validate_RejectsMultipleStatements()
    {
        var act = () => DbAdminReadOnlySqlGuard.Validate("SELECT 1; SELECT 2");
        act.Should().Throw<InvalidOperationException>();
    }

    // --- Tokenizer support for the row-projection guard ---

    [Fact]
    public void Tokenize_EmitsCastOperator_SoRowCastsAreDetectable()
    {
        DbAdminReadOnlySqlGuard.ReferencesAnyIdentifier(
                "SELECT u::text FROM Users u",
                new HashSet<string>([DbAdminReadOnlySqlGuard.CastOperator]))
            .Should().BeTrue();
    }

    [Fact]
    public void Tokenize_CastOperatorInsideStringLiteral_IsNotAToken()
    {
        DbAdminReadOnlySqlGuard.ReferencesAnyIdentifier(
                "SELECT Id FROM Workflows WHERE Name = 'a::b'",
                new HashSet<string>([DbAdminReadOnlySqlGuard.CastOperator]))
            .Should().BeFalse();
    }

    [Fact]
    public void Validate_StillAcceptsCastOperator_ItIsNotAKeyword()
    {
        var act = () => DbAdminReadOnlySqlGuard.Validate("SELECT Id::text FROM Workflows");
        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("SELECT * FROM Users FOR JSON AUTO", true)]
    [InlineData("SELECT * FROM Users for json path", true)]
    [InlineData("SELECT * FROM Users", false)]
    // A quoted identifier breaks the pair so two columns that happen to be called FOR and JSON
    // do not read as the SQL Server clause.
    [InlineData("SELECT \"FOR\", JSON FROM Users", false)]
    public void ReferencesIdentifierPair_MatchesConsecutiveUnquotedTokensOnly(string sql, bool expected)
    {
        DbAdminReadOnlySqlGuard.ReferencesIdentifierPair(sql, "FOR", "JSON")
            .Should().Be(expected);
    }
}
