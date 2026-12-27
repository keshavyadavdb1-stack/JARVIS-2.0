using System.Text.Json;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace JARVIS.WorkflowRuntime.UserWorkflows;

/// <summary>
/// SQLite-backed store for user-defined <see cref="WorkflowRecipe"/> objects.
/// Steps are serialised as JSON in the <c>steps_json</c> column.
/// </summary>
public sealed class WorkflowRecipeStore : IWorkflowRecipeStore
{
    private readonly JarvisDatabase _db;
    private readonly ILogger<WorkflowRecipeStore> _logger;

    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public WorkflowRecipeStore(JarvisDatabase db, ILogger<WorkflowRecipeStore> logger)
    {
        _db     = db;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WorkflowRecipe>> GetAllAsync()
    {
        const string sql = """
            SELECT id, name, trigger_phrase, steps_json, is_enabled, created_at
            FROM user_workflow_recipes
            ORDER BY created_at ASC;
            """;

        return await _db.ExecuteWriteAsync(async conn =>
        {
            var results = new List<WorkflowRecipe>();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                results.Add(MapRow(reader));
            return (IReadOnlyList<WorkflowRecipe>)results;
        });
    }

    /// <inheritdoc/>
    public async Task<WorkflowRecipe?> GetByTriggerAsync(string phrase)
    {
        const string sql = """
            SELECT id, name, trigger_phrase, steps_json, is_enabled, created_at
            FROM user_workflow_recipes
            WHERE is_enabled = 1
              AND lower(trigger_phrase) = lower(@phrase)
            LIMIT 1;
            """;

        return await _db.ExecuteWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@phrase", phrase);
            await using var reader = await cmd.ExecuteReaderAsync();
            return await reader.ReadAsync() ? MapRow(reader) : null;
        });
    }

    /// <inheritdoc/>
    public async Task SaveAsync(WorkflowRecipe recipe)
    {
        const string sql = """
            INSERT INTO user_workflow_recipes
                (id, name, trigger_phrase, steps_json, is_enabled, created_at)
            VALUES
                (@id, @name, @trigger, @steps, @enabled, @created)
            ON CONFLICT(id) DO UPDATE SET
                name           = excluded.name,
                trigger_phrase = excluded.trigger_phrase,
                steps_json     = excluded.steps_json,
                is_enabled     = excluded.is_enabled;
            """;

        var stepsJson = JsonSerializer.Serialize(recipe.Steps, _json);

        await _db.ExecuteWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@id",      recipe.Id);
            cmd.Parameters.AddWithValue("@name",    recipe.Name);
            cmd.Parameters.AddWithValue("@trigger", recipe.TriggerPhrase);
            cmd.Parameters.AddWithValue("@steps",   stepsJson);
            cmd.Parameters.AddWithValue("@enabled", recipe.IsEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@created", recipe.CreatedAt.ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        });

        _logger.LogDebug("[WorkflowRecipeStore] Saved recipe '{Name}' ({Id})", recipe.Name, recipe.Id);
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(string id)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM user_workflow_recipes WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", id);
            await cmd.ExecuteNonQueryAsync();
        });
        _logger.LogDebug("[WorkflowRecipeStore] Deleted recipe {Id}", id);
    }

    // ── helpers ────────────────────────────────────────────────────────────

    private static WorkflowRecipe MapRow(SqliteDataReader r)
    {
        var stepsJson = r.GetString(3);
        var steps = JsonSerializer.Deserialize<List<WorkflowStepDto>>(stepsJson, _json) ?? [];

        return new WorkflowRecipe
        {
            Id            = r.GetString(0),
            Name          = r.GetString(1),
            TriggerPhrase = r.GetString(2),
            Steps         = steps.Select(s => new WorkflowStep
            {
                Order             = s.Order,
                CapabilityId      = s.CapabilityId,
                Parameters        = s.Parameters ?? new Dictionary<string, object>(),
                Description       = s.Description,
                ContinueOnFailure = s.ContinueOnFailure,
                DelayAfterMs      = s.DelayAfterMs,
            }).ToList().AsReadOnly(),
            IsEnabled = r.GetInt32(4) == 1,
            CreatedAt = DateTimeOffset.Parse(r.GetString(5)),
        };
    }

    // DTO for JSON round-trip (avoids IReadOnlyDictionary deserialisation issues)
    private sealed class WorkflowStepDto
    {
        public int Order { get; set; }
        public string CapabilityId { get; set; } = "";
        public Dictionary<string, object>? Parameters { get; set; }
        public string? Description { get; set; }
        public bool ContinueOnFailure { get; set; }
        public int DelayAfterMs { get; set; }
    }
}
