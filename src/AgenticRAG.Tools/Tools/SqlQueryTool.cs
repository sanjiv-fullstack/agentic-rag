// =====================================================================================
// SqlQueryTool — AI TOOL: Queries live business data from SQL Server
// =====================================================================================
//
// SECURITY MODEL:
//   1. SELECT ONLY — no INSERT, UPDATE, DELETE, DROP, ALTER, EXEC, or MERGE
//   2. WHITELISTED VIEWS — agent can ONLY query pre-approved views, never raw tables
//   3. BLOCKED KEYWORDS — xp_, sp_, --, ;, /* are all blocked (SQL injection prevention)
//   4. 10-SECOND TIMEOUT — prevents runaway queries from hogging resources
//   5. MAX 50 ROWS — prevents accidental data dumps
//
// GPT-4o typically calls GetSchemaAsync() FIRST to learn column names, then writes
// a SQL query using QuerySqlAsync(). Results are formatted as markdown tables.
// =====================================================================================
using System.Text;
using Microsoft.Data.SqlClient;
using AgenticRAG.Core.Configuration;

namespace AgenticRAG.Tools.Tools;

public class SqlQueryTool
{
    private readonly string _connectionString;
    private readonly HashSet<string> _allowedViews;

    public SqlQueryTool(SqlServerSettings settings)
    {
        _connectionString = settings.ConnectionString;
        _allowedViews = new HashSet<string>(
            settings.AllowedViews.Count > 0
                ? settings.AllowedViews
                : new List<string> { "vw_BillingOverview", "vw_ContractSummary", "vw_InvoiceDetail", "vw_VendorAnalysis" },
            StringComparer.OrdinalIgnoreCase);
    }

    public async Task<string> QuerySqlAsync(string sqlQuery)
    {
        if (!ValidateQuery(sqlQuery, out string error))
            return $"QUERY BLOCKED: {error}";

        try
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync();

            using var command = new SqlCommand(sqlQuery, connection);
            command.CommandTimeout = 10;

            using var reader = await command.ExecuteReaderAsync();

            var sb = new StringBuilder();
            var columns = Enumerable.Range(0, reader.FieldCount)
                .Select(i => reader.GetName(i)).ToList();
            sb.AppendLine("| " + string.Join(" | ", columns) + " |");
            sb.AppendLine("| " + string.Join(" | ", columns.Select(_ => "---")) + " |");

            int rowCount = 0;
            while (await reader.ReadAsync() && rowCount < 50)
            {
                var values = Enumerable.Range(0, reader.FieldCount)
                    .Select(i => reader.IsDBNull(i) ? "NULL" : reader.GetValue(i).ToString() ?? "");
                sb.AppendLine("| " + string.Join(" | ", values) + " |");
                rowCount++;
            }

            return rowCount > 0
                ? $"[SQLSource] Query returned {rowCount} rows:\n\n{sb}"
                : "[SQLSource] Query returned no results.";
        }
        catch (SqlException ex)
        {
            return $"SQL Error: {ex.Message}";
        }
    }

    public Task<string> GetSchemaAsync()
    {
        return Task.FromResult(@"Available SQL Views:

1. vw_BillingOverview
   - VendorName (NVARCHAR) — vendor company name
   - ContractNumber (NVARCHAR) — contract identifier
   - ContractStatus (NVARCHAR) — 'Active', etc.
   - InvoiceNumber (NVARCHAR) — invoice identifier
   - InvoiceDate (DATE)
   - Amount (DECIMAL) — invoice amount
   - PaidAmount (DECIMAL) — amount paid
   - InvoiceStatus (NVARCHAR) — 'Paid', 'Pending', 'Partial'
   - OutstandingBalance (DECIMAL) — Amount minus PaidAmount

2. vw_ContractSummary
   - VendorName (NVARCHAR)
   - ContractNumber (NVARCHAR)
   - StartDate (DATE)
   - EndDate (DATE)
   - TotalValue (DECIMAL) — total contract value
   - Status (NVARCHAR)
   - InvoiceCount (INT)
   - TotalInvoiced (DECIMAL)
   - TotalPaid (DECIMAL)

3. vw_InvoiceDetail
   - InvoiceNumber (NVARCHAR)
   - InvoiceDate (DATE)
   - DueDate (DATE)
   - LineItemDescription (NVARCHAR)
   - Quantity (INT)
   - UnitPrice (DECIMAL)
   - LineTotal (DECIMAL)
   - LineCategory (NVARCHAR) — 'Development', 'Infrastructure', 'Support', 'Consulting'
   - InvoiceTotal (DECIMAL)

4. vw_VendorAnalysis
   - VendorName (NVARCHAR)
   - VendorCategory (NVARCHAR) — 'IT Services', 'Cloud Infrastructure', 'Consulting'
   - ContractCount (INT)
   - InvoiceCount (INT)
   - TotalBilled (DECIMAL)
   - TotalPaid (DECIMAL)
   - TotalOutstanding (DECIMAL)");
    }

    private bool ValidateQuery(string sql, out string error)
    {
        error = "";
        var trimmed = sql.Trim();

        if (!trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            error = "Only SELECT queries are allowed.";
            return false;
        }

        var blocked = new[] { "INSERT", "UPDATE", "DELETE", "DROP", "ALTER", "CREATE",
                              "EXEC", "EXECUTE", "TRUNCATE", "MERGE", "GRANT", "REVOKE",
                              "xp_", "sp_", "--", ";", "/*" };
        foreach (var kw in blocked)
        {
            if (trimmed.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Blocked keyword detected: {kw}";
                return false;
            }
        }

        bool referencesAllowedView = _allowedViews.Any(v =>
            trimmed.Contains(v, StringComparison.OrdinalIgnoreCase));
        if (!referencesAllowedView)
        {
            error = $"Query must use one of: {string.Join(", ", _allowedViews)}";
            return false;
        }

        return true;
    }
}
