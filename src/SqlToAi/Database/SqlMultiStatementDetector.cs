using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlToAi.Database;

internal static class SqlMultiStatementDetector
{
    public static bool ContainsMultipleStatements(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        var parseResult = SqlScriptDomParser.ParseScript(query);
        var script = parseResult.Script;
        if (script == null)
        {
            return false;
        }

        int nonPreambleCount = 0;
        foreach (var batch in script.Batches)
        {
            foreach (var statement in batch.Statements)
            {
                if (!IsPreambleStatement(statement))
                {
                    nonPreambleCount++;
                    if (nonPreambleCount > 1)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool IsPreambleStatement(TSqlStatement statement)
    {
        return statement is DeclareVariableStatement
            or SetVariableStatement
            or PredicateSetStatement
            or SetTransactionIsolationLevelStatement
            or SetCommandStatement
            or UseStatement;
    }
}
