// =====================================================================================
// AccessContext — Request-scoped user access context for RBAC filtering
// =====================================================================================
//
// WHAT IS THIS?
// Stores the authenticated user's role level for the current request. Used by
// DocumentSearchTool and SemanticCacheService to apply server-side access filters.
//
// HOW IT WORKS:
//   1. AgentController extracts role level from request/JWT and sets AccessContext.CurrentRoleLevel
//   2. DocumentSearchTool reads it to build OData filter: "min_role_level le {roleLevel}"
//   3. SemanticCacheService reads it to scope cache entries by role level
//   4. AsyncLocal ensures each request has its own isolated context (thread-safe)
//
// ROLE LEVELS:
//   1 = Employee  — sees employee-level documents only
//   2 = Manager   — sees employee + manager documents
//
// SECURITY: The filter is ALWAYS applied server-side in Azure AI Search. The LLM never
// controls which role level to use — it comes from the authenticated user's claims.
//
// WHY AsyncLocal? DocumentSearchTool is a singleton registered behind an MCP HTTP hop.
// We can't inject request-scoped state via constructor. AsyncLocal flows automatically
// through async/await without changing tool signatures or the MCP protocol.
//
// INTERVIEW TIP: "We use an AsyncLocal accessor to flow the user's role level from
// the API controller into the search tool — without changing the MCP protocol or
// tool signatures. The search filter is always server-side, never client-controlled."
// =====================================================================================
namespace AgenticRAG.Core.Configuration;

public static class AccessContext
{
    private static readonly AsyncLocal<int> _roleLevel = new();

    /// <summary>
    /// The authenticated user's role level for the current request.
    /// 1 = Employee (sees employee docs only), 2 = Manager (sees employee + manager docs).
    /// Defaults to 1 (least privilege) if not explicitly set.
    /// </summary>
    public static int CurrentRoleLevel
    {
        get => _roleLevel.Value == 0 ? 1 : _roleLevel.Value;  // Default to employee (least privilege)
        set => _roleLevel.Value = value;
    }

    /// <summary>
    /// Builds the OData filter string for Azure AI Search based on current role level.
    /// Manager (2) → "min_role_level le 2" → sees employee + manager docs.
    /// Employee (1) → "min_role_level le 1" → sees employee docs only.
    /// </summary>
    public static string BuildSearchFilter()
    {
        return $"min_role_level le {CurrentRoleLevel}";
    }
}