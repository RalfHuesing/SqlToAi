using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using SqlToAi.Anonymization;
using SqlToAi.Domain;
using SqlToAi.Mcp;

namespace SqlToAi.Database;

public sealed partial class QueryExecutionService
{
    internal sealed class RowAnonymizationTracker
    {
        public bool WasAnonymized { get; set; }
        public List<string> AnonymizedColumns { get; } = [];
        public List<string> SearchableTokenColumns { get; } = [];

        public void RecordAnonymizedColumn(string qualifiedName, bool searchable)
        {
            WasAnonymized = true;
            if (!AnonymizedColumns.Contains(qualifiedName))
            {
                AnonymizedColumns.Add(qualifiedName);
            }
            if (searchable && !SearchableTokenColumns.Contains(qualifiedName))
            {
                SearchableTokenColumns.Add(qualifiedName);
            }
        }
    }

    // The real source of an output column from the reader's schema table, never the query's output alias
    // (SELECT SSN AS RecordId must not be judged by "RecordId"). A part is null when the provider cannot
    // resolve it; the anonymizer then treats the column fail-safe (never excluded via the plain pattern list).
    internal sealed record ColumnOrigin(string? TableName, string? ColumnName, string? SchemaName);

    internal sealed record ResultColumn(int Ordinal, string Name);

    internal sealed record AnonymizationContext(
        bool Anonymize,
        ColumnOrigin?[]? ColumnOrigins,
        bool[]? CentralExclusions,
        bool UseTokenization,
        DatabaseTargetContext Target);

    internal static async Task<AnonymizationContext> ResolveAnonymizationContextAsync(
        DbDataReader reader,
        ResultColumn[] columns,
        bool anonymize,
        DatabaseTargetContext target,
        AccessLevel loginLevel,
        IAnonymizationRuleProvider? ruleProvider,
        bool useTokenization,
        CancellationToken cancellationToken)
    {
        if (!anonymize)
        {
            return new AnonymizationContext(false, null, null, false, target);
        }

        var columnOrigins = GetColumnOrigins(reader);
        bool[]? centralExclusions = ruleProvider != null
            ? await ResolveCentralExclusionsAsync(ruleProvider, target, loginLevel, columns, columnOrigins, cancellationToken).ConfigureAwait(false)
            : null;

        return new AnonymizationContext(true, columnOrigins, centralExclusions, useTokenization, target);
    }

    private Task<AnonymizationContext> ResolveAnonymizationContextAsync(
        DbDataReader reader,
        ResultColumn[] columns,
        bool anonymize,
        DatabaseTargetContext target,
        AccessLevel loginLevel,
        CancellationToken cancellationToken) =>
        ResolveAnonymizationContextAsync(reader, columns, anonymize, target, loginLevel, _anonymizationRuleProvider, _tokenizationOptions.IsUsable, cancellationToken);

    // One rule lookup per column ordinal instead of per row. The base schema is part of the lookup, so a same-named table
    // in another schema never inherits a rule scoped to a different schema.
    private static async Task<bool[]> ResolveCentralExclusionsAsync(
        IAnonymizationRuleProvider ruleProvider,
        DatabaseTargetContext target, AccessLevel loginLevel, ResultColumn[] columns, ColumnOrigin?[] columnOrigins, CancellationToken cancellationToken)
    {
        var result = new bool[columnOrigins.Length];
        foreach (var column in columns)
        {
            ColumnOrigin? origin = columnOrigins[column.Ordinal];
            if (origin is null
                || string.IsNullOrWhiteSpace(origin.SchemaName)
                || string.IsNullOrWhiteSpace(origin.TableName)
                || string.IsNullOrWhiteSpace(origin.ColumnName))
            {
                continue;
            }

            result[column.Ordinal] = await ruleProvider.IsExcludedAsync(
                target, loginLevel, origin.SchemaName, origin.TableName, origin.ColumnName, cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    private void AppendSerializedRow(
        StringBuilder sb,
        DbDataReader reader,
        ResultColumn[] columns,
        AnonymizationContext anonCtx,
        RowAnonymizationTracker tracker)
    {
        var rowDict = new Dictionary<string, object?>(columns.Length, StringComparer.OrdinalIgnoreCase);

        foreach (var column in columns)
        {
            object? raw = reader.IsDBNull(column.Ordinal) ? null : reader.GetValue(column.Ordinal);
            raw = AnonymizeCell(column.Name, raw, anonCtx, column.Ordinal, tracker);
            rowDict[column.Name] = raw;
        }

        sb.AppendLine(JsonSerializer.Serialize(rowDict, typeof(Dictionary<string, object?>), McpJsonContext.Default));
    }

    internal static object? AnonymizeCell(
        IAnonymizer anonymizer,
        string columnName,
        object? raw,
        AnonymizationContext anonCtx,
        int columnIndex,
        RowAnonymizationTracker tracker)
    {
        if (!anonCtx.Anonymize || raw is not string strVal)
        {
            return raw;
        }

        if (IsFlagSet(anonCtx.CentralExclusions, columnIndex))
        {
            return raw;
        }

        ColumnOrigin? origin = anonCtx.ColumnOrigins != null && columnIndex < anonCtx.ColumnOrigins.Length ? anonCtx.ColumnOrigins[columnIndex] : null;
        string? tableName = origin?.TableName;
        var columnContext = new AnonymizationColumnContext(tableName, origin?.ColumnName, origin?.SchemaName);
        string anonymizedValue = anonCtx.UseTokenization
            ? anonymizer.Tokenize(strVal, columnContext, anonCtx.Target)
            : anonymizer.Anonymize(strVal, columnContext);

        if (anonymizedValue != strVal)
        {
            // Deliberately reports the alias (columnName), not the origin column: the alias is the JSON key
            // the AI sees in the result. Only the exclusion decision above is origin-based.
            string qualifiedName = string.IsNullOrEmpty(tableName) ? columnName : $"{tableName}.{columnName}";
            tracker.RecordAnonymizedColumn(qualifiedName, anonCtx.UseTokenization);
        }

        return anonymizedValue;
    }

    private object? AnonymizeCell(
        string columnName,
        object? raw,
        AnonymizationContext anonCtx,
        int columnIndex,
        RowAnonymizationTracker tracker) =>
        AnonymizeCell(_anonymizer, columnName, raw, anonCtx, columnIndex, tracker);

    private static bool IsFlagSet(bool[]? flags, int index) =>
        flags != null && index < flags.Length && flags[index];

    internal static ColumnOrigin?[] GetColumnOrigins(DbDataReader reader)
    {
        var origins = new ColumnOrigin?[reader.FieldCount];
        try
        {
            var schemaTable = reader.GetSchemaTable();
            if (schemaTable != null)
            {
                PopulateColumnOrigins(schemaTable, origins);
            }
        }
        catch (Exception ignored)
        {
            _ = ignored; // Safe fallback: schema table not available for this provider
        }
        return origins;
    }

    private static void PopulateColumnOrigins(DataTable schemaTable, ColumnOrigin?[] origins)
    {
        bool hasOrdinal = schemaTable.Columns.Contains("ColumnOrdinal");
        bool hasBaseTable = schemaTable.Columns.Contains("BaseTableName");
        bool hasBaseColumn = schemaTable.Columns.Contains("BaseColumnName");
        bool hasBaseSchema = schemaTable.Columns.Contains("BaseSchemaName");

        for (int i = 0; i < schemaTable.Rows.Count; i++)
        {
            var row = schemaTable.Rows[i];
            int ordinal = hasOrdinal ? Convert.ToInt32(row["ColumnOrdinal"], System.Globalization.CultureInfo.InvariantCulture) : i;
            if (ordinal < 0 || ordinal >= origins.Length)
            {
                continue;
            }

            origins[ordinal] = new ColumnOrigin(
                ReadOriginValue(row, "BaseTableName", hasBaseTable),
                ReadOriginValue(row, "BaseColumnName", hasBaseColumn),
                ReadOriginValue(row, "BaseSchemaName", hasBaseSchema));
        }
    }

    private static string? ReadOriginValue(DataRow row, string columnName, bool columnAvailable)
    {
        if (!columnAvailable)
        {
            return null;
        }
        string? value = row[columnName]?.ToString();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    internal static ResultColumn[] GetColumnNames(DbDataReader reader)
    {
        var hiddenOrdinals = new HashSet<int>();
        try
        {
            var schemaTable = reader.GetSchemaTable();
            if (schemaTable?.Columns.Contains("IsHidden") == true)
            {
                bool hasOrdinal = schemaTable.Columns.Contains("ColumnOrdinal");
                for (int i = 0; i < schemaTable.Rows.Count; i++)
                {
                    var row = schemaTable.Rows[i];
                    if (row["IsHidden"] is true)
                    {
                        hiddenOrdinals.Add(hasOrdinal
                            ? Convert.ToInt32(row["ColumnOrdinal"], System.Globalization.CultureInfo.InvariantCulture)
                            : i);
                    }
                }
            }
        }
        catch (Exception ignored)
        {
            _ = ignored; // Preserve all fields when schema metadata is unavailable.
            hiddenOrdinals.Clear();
        }

        var columns = new List<ResultColumn>(reader.FieldCount);
        for (int i = 0; i < reader.FieldCount; i++)
        {
            if (!hiddenOrdinals.Contains(i))
            {
                columns.Add(new ResultColumn(i, reader.GetName(i)));
            }
        }
        return columns.ToArray();
    }
}
