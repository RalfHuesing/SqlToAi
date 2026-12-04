using System.Collections.Generic;
using System.IO;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlToAi.Database;

internal readonly record struct SqlParseResult(TSqlFragment? Fragment, IList<ParseError> Errors)
{
    public bool Success => Errors.Count == 0 && Fragment is not null;
}

internal readonly record struct SqlScriptParseResult(TSqlScript? Script, IList<ParseError> Errors)
{
    public bool Success => Errors.Count == 0 && Script is not null;
}

internal static class SqlScriptDomParser
{
    public static TSql150Parser CreateParser()
    {
        return new TSql150Parser(initialQuotedIdentifiers: true, SqlEngineType.All);
    }

    public static SqlParseResult Parse(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return new SqlParseResult(null, []);
        }

        var parser = CreateParser();
        using var reader = new StringReader(sql);
        var fragment = parser.Parse(reader, out IList<ParseError> errors);
        return new SqlParseResult(fragment, errors);
    }

    public static SqlScriptParseResult ParseScript(string? sql)
    {
        var result = Parse(sql);
        return new SqlScriptParseResult(result.Fragment as TSqlScript, result.Errors);
    }
}
