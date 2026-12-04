using System.Globalization;
using System.Text;

namespace SqlToAi.Tests.TestSupport;

internal static class ShowPlanTestHelper
{
    // Columns must be passed in CREATE INDEX order: equality, then inequality, then include.
    public static string BuildShowPlanXml(double impact, string table, IReadOnlyList<ColumnSpec> columns)
    {
        var sb = new StringBuilder();
        sb.Append("<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\">\n");
        sb.Append("  <BatchSequence>\n");
        sb.Append("    <Batch>\n");
        sb.Append("      <Statements>\n");
        sb.Append("        <StmtSimple>\n");
        sb.Append("          <QueryPlan>\n");
        sb.Append("            <MissingIndexes>\n");
        sb.Append("              <MissingIndexGroup Impact=\"")
          .Append(impact.ToString("F1", CultureInfo.InvariantCulture))
          .Append("\">\n");
        sb.Append("                <MissingIndex Table=\"").Append(table).Append("\">\n");
        foreach (ColumnSpec col in columns)
        {
            sb.Append("                  <ColumnGroup Usage=\"").Append(col.Usage).Append("\">\n");
            sb.Append("                    <Column Name=\"").Append(col.Name).Append('"');
            if (col.Descending.HasValue)
            {
                sb.Append(" Descending=\"").Append(col.Descending.Value ? "True" : "False").Append('"');
            }
            sb.Append(" />\n");
            sb.Append("                  </ColumnGroup>\n");
        }
        sb.Append("                </MissingIndex>\n");
        sb.Append("              </MissingIndexGroup>\n");
        sb.Append("            </MissingIndexes>\n");
        sb.Append("          </QueryPlan>\n");
        sb.Append("        </StmtSimple>\n");
        sb.Append("      </Statements>\n");
        sb.Append("    </Batch>\n");
        sb.Append("  </BatchSequence>\n");
        sb.Append("</ShowPlanXML>\n");
        return sb.ToString();
    }
}
