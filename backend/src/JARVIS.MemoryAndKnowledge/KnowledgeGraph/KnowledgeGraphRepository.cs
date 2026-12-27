using System.Text.Json;
using JARVIS.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.KnowledgeGraph;

/// <summary>
/// ADR-026: Knowledge Graph as relational node/edge storage in SQLite.
/// Provides CRUD operations and graph traversal queries.
/// </summary>
public sealed class KnowledgeGraphRepository
{
    private readonly JarvisDatabase _db;
    private readonly ILogger<KnowledgeGraphRepository> _logger;

    public KnowledgeGraphRepository(JarvisDatabase db, ILogger<KnowledgeGraphRepository> logger)
    {
        _db = db;
        _logger = logger;
    }

    // ── Node Operations ────────────────────────────────────────────────────

    public async Task<GraphNode?> GetNodeAsync(string nodeId, CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, type, label, properties, created_at FROM kg_nodes WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", nodeId);

        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            return new GraphNode(
                Id: reader.GetString(0),
                Type: reader.GetString(1),
                Label: reader.GetString(2),
                Properties: ParseProperties(reader.IsDBNull(3) ? null : reader.GetString(3)),
                CreatedAt: DateTime.Parse(reader.GetString(4)));
        }

        return null;
    }

    public async Task<List<GraphNode>> GetNodesByTypeAsync(string type, CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, type, label, properties, created_at FROM kg_nodes WHERE type = @type ORDER BY created_at DESC";
        cmd.Parameters.AddWithValue("@type", type);

        var nodes = new List<GraphNode>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            nodes.Add(new GraphNode(
                Id: reader.GetString(0),
                Type: reader.GetString(1),
                Label: reader.GetString(2),
                Properties: ParseProperties(reader.IsDBNull(3) ? null : reader.GetString(3)),
                CreatedAt: DateTime.Parse(reader.GetString(4))));
        }

        return nodes;
    }

    public async Task<List<GraphNode>> SearchNodesByLabelAsync(string searchTerm, CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, type, label, properties, created_at FROM kg_nodes WHERE label LIKE @search ORDER BY created_at DESC LIMIT 50";
        cmd.Parameters.AddWithValue("@search", $"%{searchTerm}%");

        var nodes = new List<GraphNode>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            nodes.Add(new GraphNode(
                Id: reader.GetString(0),
                Type: reader.GetString(1),
                Label: reader.GetString(2),
                Properties: ParseProperties(reader.IsDBNull(3) ? null : reader.GetString(3)),
                CreatedAt: DateTime.Parse(reader.GetString(4))));
        }

        return nodes;
    }

    public async Task<string> CreateNodeAsync(
        string type,
        string label,
        Dictionary<string, object>? properties = null,
        CancellationToken ct = default)
    {
        var nodeId = Guid.NewGuid().ToString();
        var propertiesJson = properties != null ? JsonSerializer.Serialize(properties) : null;

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO kg_nodes (id, type, label, properties, created_at)
                VALUES (@id, @type, @label, @properties, @created_at)
                """;
            cmd.Parameters.AddWithValue("@id", nodeId);
            cmd.Parameters.AddWithValue("@type", type);
            cmd.Parameters.AddWithValue("@label", label);
            cmd.Parameters.AddWithValue("@properties", propertiesJson ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("@created_at", DateTime.UtcNow.ToString("o"));

            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);

        _logger.LogInformation("Created knowledge graph node: {NodeId} ({Type}: {Label})", nodeId, type, label);
        return nodeId;
    }

    public async Task UpdateNodePropertiesAsync(
        string nodeId,
        Dictionary<string, object> properties,
        CancellationToken ct = default)
    {
        var propertiesJson = JsonSerializer.Serialize(properties);

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE kg_nodes SET properties = @properties WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", nodeId);
            cmd.Parameters.AddWithValue("@properties", propertiesJson);

            var rows = await cmd.ExecuteNonQueryAsync(ct);
            if (rows == 0)
                throw new InvalidOperationException($"Node {nodeId} not found");
        }, ct);

        _logger.LogInformation("Updated knowledge graph node properties: {NodeId}", nodeId);
    }

    public async Task DeleteNodeAsync(string nodeId, CancellationToken ct = default)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var transaction = conn.BeginTransaction();

            try
            {
                // Delete all edges connected to this node
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM kg_edges WHERE source_id = @id OR target_id = @id";
                    cmd.Parameters.AddWithValue("@id", nodeId);
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                // Delete the node
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM kg_nodes WHERE id = @id";
                    cmd.Parameters.AddWithValue("@id", nodeId);
                    var rows = await cmd.ExecuteNonQueryAsync(ct);
                    if (rows == 0)
                        throw new InvalidOperationException($"Node {nodeId} not found");
                }

                transaction.Commit();
                _logger.LogInformation("Deleted knowledge graph node and connected edges: {NodeId}", nodeId);
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }, ct);
    }

    // ── Edge Operations ────────────────────────────────────────────────────

    public async Task<GraphEdge?> GetEdgeAsync(string edgeId, CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, source_id, target_id, relation_type, properties, created_at FROM kg_edges WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", edgeId);

        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            return new GraphEdge(
                Id: reader.GetString(0),
                SourceId: reader.GetString(1),
                TargetId: reader.GetString(2),
                RelationType: reader.GetString(3),
                Properties: ParseProperties(reader.IsDBNull(4) ? null : reader.GetString(4)),
                CreatedAt: DateTime.Parse(reader.GetString(5)));
        }

        return null;
    }

    public async Task<List<GraphEdge>> GetEdgesFromNodeAsync(
        string nodeId,
        string? relationType = null,
        CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        using var cmd = conn.CreateCommand();

        if (relationType != null)
        {
            cmd.CommandText = "SELECT id, source_id, target_id, relation_type, properties, created_at FROM kg_edges WHERE source_id = @nodeId AND relation_type = @relationType ORDER BY created_at DESC";
            cmd.Parameters.AddWithValue("@nodeId", nodeId);
            cmd.Parameters.AddWithValue("@relationType", relationType);
        }
        else
        {
            cmd.CommandText = "SELECT id, source_id, target_id, relation_type, properties, created_at FROM kg_edges WHERE source_id = @nodeId ORDER BY created_at DESC";
            cmd.Parameters.AddWithValue("@nodeId", nodeId);
        }

        var edges = new List<GraphEdge>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            edges.Add(new GraphEdge(
                Id: reader.GetString(0),
                SourceId: reader.GetString(1),
                TargetId: reader.GetString(2),
                RelationType: reader.GetString(3),
                Properties: ParseProperties(reader.IsDBNull(4) ? null : reader.GetString(4)),
                CreatedAt: DateTime.Parse(reader.GetString(5))));
        }

        return edges;
    }

    public async Task<List<GraphEdge>> GetEdgesToNodeAsync(
        string nodeId,
        string? relationType = null,
        CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        using var cmd = conn.CreateCommand();

        if (relationType != null)
        {
            cmd.CommandText = "SELECT id, source_id, target_id, relation_type, properties, created_at FROM kg_edges WHERE target_id = @nodeId AND relation_type = @relationType ORDER BY created_at DESC";
            cmd.Parameters.AddWithValue("@nodeId", nodeId);
            cmd.Parameters.AddWithValue("@relationType", relationType);
        }
        else
        {
            cmd.CommandText = "SELECT id, source_id, target_id, relation_type, properties, created_at FROM kg_edges WHERE target_id = @nodeId ORDER BY created_at DESC";
            cmd.Parameters.AddWithValue("@nodeId", nodeId);
        }

        var edges = new List<GraphEdge>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            edges.Add(new GraphEdge(
                Id: reader.GetString(0),
                SourceId: reader.GetString(1),
                TargetId: reader.GetString(2),
                RelationType: reader.GetString(3),
                Properties: ParseProperties(reader.IsDBNull(4) ? null : reader.GetString(4)),
                CreatedAt: DateTime.Parse(reader.GetString(5))));
        }

        return edges;
    }

    public async Task<string> CreateEdgeAsync(
        string sourceId,
        string targetId,
        string relationType,
        Dictionary<string, object>? properties = null,
        CancellationToken ct = default)
    {
        var edgeId = Guid.NewGuid().ToString();
        var propertiesJson = properties != null ? JsonSerializer.Serialize(properties) : null;

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO kg_edges (id, source_id, target_id, relation_type, properties, created_at)
                VALUES (@id, @source, @target, @type, @properties, @created_at)
                """;
            cmd.Parameters.AddWithValue("@id", edgeId);
            cmd.Parameters.AddWithValue("@source", sourceId);
            cmd.Parameters.AddWithValue("@target", targetId);
            cmd.Parameters.AddWithValue("@type", relationType);
            cmd.Parameters.AddWithValue("@properties", propertiesJson ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("@created_at", DateTime.UtcNow.ToString("o"));

            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);

        _logger.LogInformation("Created knowledge graph edge: {EdgeId} ({SourceId} --{RelationType}--> {TargetId})",
            edgeId, sourceId, relationType, targetId);
        return edgeId;
    }

    public async Task DeleteEdgeAsync(string edgeId, CancellationToken ct = default)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM kg_edges WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", edgeId);

            var rows = await cmd.ExecuteNonQueryAsync(ct);
            if (rows == 0)
                throw new InvalidOperationException($"Edge {edgeId} not found");
        }, ct);

        _logger.LogInformation("Deleted knowledge graph edge: {EdgeId}", edgeId);
    }

    /// <summary>
    /// Alias for GetEdgesFromNodeAsync - gets outgoing edges from a node.
    /// </summary>
    public Task<List<GraphEdge>> GetOutgoingEdgesAsync(string nodeId, CancellationToken ct = default)
        => GetEdgesFromNodeAsync(nodeId, null, ct);

    /// <summary>
    /// Alias for GetEdgesToNodeAsync - gets incoming edges to a node.
    /// </summary>
    public Task<List<GraphEdge>> GetIncomingEdgesAsync(string nodeId, CancellationToken ct = default)
        => GetEdgesToNodeAsync(nodeId, null, ct);

    // ── Graph Traversal ────────────────────────────────────────────────────

    /// <summary>
    /// Get all neighbors of a node (nodes connected by any edge, incoming or outgoing).
    /// </summary>
    public async Task<List<GraphNode>> GetNeighborsAsync(
        string nodeId,
        int maxDepth = 1,
        CancellationToken ct = default)
    {
        var visited = new HashSet<string> { nodeId };
        var neighbors = new List<GraphNode>();
        var currentLevel = new List<string> { nodeId };

        for (int depth = 0; depth < maxDepth; depth++)
        {
            var nextLevel = new List<string>();

            foreach (var currentNodeId in currentLevel)
            {
                // Get outgoing edges
                var outgoingEdges = await GetEdgesFromNodeAsync(currentNodeId, null, ct);
                foreach (var edge in outgoingEdges)
                {
                    if (!visited.Contains(edge.TargetId))
                    {
                        visited.Add(edge.TargetId);
                        nextLevel.Add(edge.TargetId);

                        var node = await GetNodeAsync(edge.TargetId, ct);
                        if (node != null)
                            neighbors.Add(node);
                    }
                }

                // Get incoming edges
                var incomingEdges = await GetEdgesToNodeAsync(currentNodeId, null, ct);
                foreach (var edge in incomingEdges)
                {
                    if (!visited.Contains(edge.SourceId))
                    {
                        visited.Add(edge.SourceId);
                        nextLevel.Add(edge.SourceId);

                        var node = await GetNodeAsync(edge.SourceId, ct);
                        if (node != null)
                            neighbors.Add(node);
                    }
                }
            }

            currentLevel = nextLevel;
            if (currentLevel.Count == 0)
                break;
        }

        return neighbors;
    }

    /// <summary>
    /// Find the shortest path between two nodes using breadth-first search.
    /// </summary>
    public async Task<List<string>?> FindShortestPathAsync(
        string startNodeId,
        string endNodeId,
        CancellationToken ct = default)
    {
        if (startNodeId == endNodeId)
            return new List<string> { startNodeId };

        var visited = new HashSet<string>();
        var queue = new Queue<(string nodeId, List<string> path)>();
        queue.Enqueue((startNodeId, new List<string> { startNodeId }));
        visited.Add(startNodeId);

        while (queue.Count > 0)
        {
            var (currentNodeId, path) = queue.Dequeue();

            // Get all connected nodes
            var outgoingEdges = await GetEdgesFromNodeAsync(currentNodeId, null, ct);
            var incomingEdges = await GetEdgesToNodeAsync(currentNodeId, null, ct);

            var connectedNodeIds = outgoingEdges.Select(e => e.TargetId)
                .Concat(incomingEdges.Select(e => e.SourceId))
                .Distinct();

            foreach (var neighborId in connectedNodeIds)
            {
                if (neighborId == endNodeId)
                {
                    var finalPath = new List<string>(path) { endNodeId };
                    return finalPath;
                }

                if (!visited.Contains(neighborId))
                {
                    visited.Add(neighborId);
                    var newPath = new List<string>(path) { neighborId };
                    queue.Enqueue((neighborId, newPath));
                }
            }
        }

        return null; // No path found
    }

    // ── Statistics ─────────────────────────────────────────────────────────

    public async Task<KnowledgeGraphStats> GetStatsAsync(CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;

        int nodeCount, edgeCount;
        Dictionary<string, int> nodesByType = new();
        Dictionary<string, int> edgesByType = new();

        // Count nodes
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM kg_nodes";
            nodeCount = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }

        // Count edges
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM kg_edges";
            edgeCount = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }

        // Nodes by type
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT type, COUNT(*) FROM kg_nodes GROUP BY type";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                nodesByType[reader.GetString(0)] = reader.GetInt32(1);
            }
        }

        // Edges by type
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT relation_type, COUNT(*) FROM kg_edges GROUP BY relation_type";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                edgesByType[reader.GetString(0)] = reader.GetInt32(1);
            }
        }

        return new KnowledgeGraphStats(nodeCount, edgeCount, nodesByType, edgesByType);
    }

    // ── Helper Methods ─────────────────────────────────────────────────────

    private static Dictionary<string, object>? ParseProperties(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object>>(json);
        }
        catch
        {
            return null;
        }
    }
}

// ── Models ─────────────────────────────────────────────────────────────────

public sealed record GraphNode(
    string Id,
    string Type,
    string Label,
    Dictionary<string, object>? Properties,
    DateTime CreatedAt);

public sealed record GraphEdge(
    string Id,
    string SourceId,
    string TargetId,
    string RelationType,
    Dictionary<string, object>? Properties,
    DateTime CreatedAt);

public sealed record KnowledgeGraphStats(
    int TotalNodes,
    int TotalEdges,
    Dictionary<string, int> NodesByType,
    Dictionary<string, int> EdgesByType);
