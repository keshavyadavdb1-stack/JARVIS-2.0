namespace JARVIS.Infrastructure.Database;

/// <summary>
/// All database migrations in version order.
    /// Migrations are forward-only with pre-migration backup (ADR-019).
    /// Each migration is applied atomically inside a transaction.
    /// A migration that fails rolls back completely — never leaves partial schema.
    /// </summary>
    public static class DatabaseMigrations
    {
        public static IReadOnlyList<Migration> All { get; } = new List<Migration>
        {
            new(1, "Initial schema: audit log", MigrationSql.V001_AuditLog),
            new(2, "Permission grants store", MigrationSql.V002_PermissionGrants),
            new(3, "Memory: conversation archive and preferences", MigrationSql.V003_Memory),
            new(4, "Scheduling: schedule definitions", MigrationSql.V004_Scheduling),
            new(5, "Workflow runtime: run state and checkpoints", MigrationSql.V005_Workflows),
            new(6, "Plugin registry", MigrationSql.V006_Plugins),
            new(7, "Knowledge graph: nodes and edges", MigrationSql.V007_KnowledgeGraph),
            new(8, "Plugin signature metadata and permissions", MigrationSql.V008_PluginSignatureMetadata),
            new(9, "Memory FTS5 content-table triggers", MigrationSql.V009_MemoryFtsTriggers),
            new(10, "PHASE 2: Workflow compensation log", MigrationSql.V010_WorkflowCompensation),
            new(11, "PHASE 3: Enhanced scheduling with holiday calendar and weekend skipping", MigrationSql.V011_EnhancedScheduling),
            new(12, "PHASE 3: Plugin marketplace metadata columns", MigrationSql.V012_PluginMarketplaceMetadata),
            new(13, "PHASE 4: Conversational turns and entity memory", MigrationSql.V013_ConversationalMemory),
            new(14, "PHASE 4: Smart notification rules and Do Not Disturb settings", MigrationSql.V014_SmartNotifications),
            new(15, "PHASE 4: User-defined workflow recipes", MigrationSql.V015_UserWorkflowRecipes),
            new(16, "PHASE 6: Embedding vectors for semantic memory", MigrationSql.V016_EmbeddingVectors),
            new(17, "PHASE 7.2: Conversation threads and turn relationships", MigrationSql.V017_ConversationThreading),
            new(18, "PHASE 8.1: Field-level encryption metadata", MigrationSql.V018_EncryptionMetadata),
            new(19, "PHASE 8.2: Memory access control grants", MigrationSql.V019_AccessControl),
            new(20, "PHASE 8.3: Memory audit log", MigrationSql.V020_AuditLog),
            new(21, "PHASE 8.4: Consent management", MigrationSql.V021_ConsentManagement),
            new(22, "PHASE 10: Convert memory sensitivity from TEXT to INTEGER", MigrationSql.V022_SensitivityToInteger),
            new(23, "PHASE 11: Notification delivery history and retry tracking", MigrationSql.V023_NotificationHistory),
            new(25, "PHASE 11: Reminder category and priority support", MigrationSql.V025_ReminderCategoryPriority),
            new(26, "Dashboard: system health snapshots", MigrationSql.V026_SystemHealthSnapshots),
            new(27, "Dashboard: command history and usage analytics", MigrationSql.V027_DashboardAnalytics),
            new(28, "F38: Do-not-disturb schedule off by default", MigrationSql.V028_DndScheduleOffByDefault),
        };
    }

public sealed record Migration(int Version, string Description, string Sql);

internal static class MigrationSql
{
    // V001 — Audit log (ADR-034, append-only, Invariant 13)
    public const string V001_AuditLog = """
        CREATE TABLE IF NOT EXISTS audit_log (
            id                  INTEGER PRIMARY KEY AUTOINCREMENT,
            event_id            TEXT NOT NULL UNIQUE,       -- for exactly-once-effect dedup
            event_code          TEXT NOT NULL,
            correlation_id      TEXT NOT NULL,
            actor_module        TEXT NOT NULL,
            capability_id       TEXT,
            outcome             TEXT,
            detail              TEXT,
            is_security_relevant INTEGER NOT NULL DEFAULT 0,
            recorded_at         TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_audit_correlation ON audit_log(correlation_id);
        CREATE INDEX IF NOT EXISTS idx_audit_event_code  ON audit_log(event_code);
        CREATE INDEX IF NOT EXISTS idx_audit_recorded_at ON audit_log(recorded_at);
        """;

    // V002 — Permission grants (IFC-PT-02, ADR-015)
    public const string V002_PermissionGrants = """
        CREATE TABLE IF NOT EXISTS permission_grants (
            id                  INTEGER PRIMARY KEY AUTOINCREMENT,
            capability_id       TEXT NOT NULL,
            permission_scope    TEXT NOT NULL,
            grant_scope         TEXT NOT NULL,   -- once/session/persistent/attended-only/denied
            granted_at          TEXT NOT NULL,
            expires_at          TEXT,
            prompt_id           TEXT NOT NULL,
            UNIQUE(capability_id, permission_scope)
        );
        """;

    // V003 — Memory (ADR-024/025, IFC-MK-01)
    public const string V003_Memory = """
        CREATE TABLE IF NOT EXISTS memory_records (
            id                  TEXT PRIMARY KEY,   -- UUID
            record_type         TEXT NOT NULL,
            content             TEXT NOT NULL,
            sensitivity         TEXT NOT NULL,
            provenance_source   TEXT NOT NULL,
            confidence          REAL NOT NULL DEFAULT 1.0,
            created_at          TEXT NOT NULL,
            last_confirmed_at   TEXT NOT NULL,
            expires_at          TEXT,
            is_deleted          INTEGER NOT NULL DEFAULT 0,
            deletion_cascade_complete INTEGER NOT NULL DEFAULT 1
        );
        CREATE INDEX IF NOT EXISTS idx_memory_type      ON memory_records(record_type);
        CREATE INDEX IF NOT EXISTS idx_memory_sensitivity ON memory_records(sensitivity);
        CREATE VIRTUAL TABLE IF NOT EXISTS memory_fts USING fts5(content, content='memory_records', content_rowid='rowid');
        """;

    // V004 — Scheduling (IFC-SC-01, ADR-029)
    public const string V004_Scheduling = """
        CREATE TABLE IF NOT EXISTS schedules (
            id              TEXT PRIMARY KEY,
            display_name    TEXT NOT NULL,
            trigger_json    TEXT NOT NULL,
            handler_ref     TEXT NOT NULL,
            misfire_policy  TEXT NOT NULL,
            timezone_id     TEXT NOT NULL,
            is_enabled      INTEGER NOT NULL DEFAULT 1,
            next_fire_time  TEXT,
            created_at      TEXT NOT NULL
        );
        """;

    // V005 — Workflow runs (IFC-WF-01, ADR-028)
    public const string V005_Workflows = """
        CREATE TABLE IF NOT EXISTS workflow_runs (
            id                  TEXT PRIMARY KEY,
            definition_id       TEXT NOT NULL,
            status              TEXT NOT NULL,
            current_step_index  INTEGER NOT NULL DEFAULT 0,
            suspension_reason   TEXT,
            started_at          TEXT NOT NULL,
            completed_at        TEXT,
            checkpoint_json     TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_wf_status ON workflow_runs(status);
        """;

    // V006 — Plugin registry (IFC-PP-01, ADR-016)
    public const string V006_Plugins = """
        CREATE TABLE IF NOT EXISTS plugins (
            id              TEXT PRIMARY KEY,
            version         TEXT NOT NULL,
            trust_tier      TEXT NOT NULL,
            manifest_json   TEXT NOT NULL,
            status          TEXT NOT NULL,
            fault_count     INTEGER NOT NULL DEFAULT 0,
            installed_at    TEXT NOT NULL,
            quarantined_at  TEXT
        );
        """;

    // V007 — Knowledge graph (ADR-026, relational node/edge in SQLite)
    public const string V007_KnowledgeGraph = """
        CREATE TABLE IF NOT EXISTS kg_nodes (
            id          TEXT PRIMARY KEY,
            type        TEXT NOT NULL,
            label       TEXT NOT NULL,
            properties  TEXT,           -- JSON
            created_at  TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS kg_edges (
            id              TEXT PRIMARY KEY,
            source_id       TEXT NOT NULL REFERENCES kg_nodes(id),
            target_id       TEXT NOT NULL REFERENCES kg_nodes(id),
            relation_type   TEXT NOT NULL,
            properties      TEXT,       -- JSON
            created_at      TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_kg_edge_source ON kg_edges(source_id);
        CREATE INDEX IF NOT EXISTS idx_kg_edge_target ON kg_edges(target_id);
        """;

    // V008 — Plugin signature metadata and permissions (FEAT-3)
    public const string V008_PluginSignatureMetadata = """
        ALTER TABLE plugins ADD COLUMN signature_verified_at TEXT;
        ALTER TABLE plugins ADD COLUMN signature_thumbprint TEXT;
        ALTER TABLE plugins ADD COLUMN binary_path TEXT;
        ALTER TABLE plugins ADD COLUMN declared_permissions TEXT;
        """;

    // V009 — Memory FTS5 content-table triggers (BUG-5)
    // Keeps memory_fts index in sync with memory_records after INSERT, UPDATE, DELETE.
    // The after-UPDATE trigger writes empty string as content when is_deleted=1 so the
    // FTS index entry is cleared on soft-delete without a hard DELETE on memory_records.
    // The final rebuild INSERT backfills any rows inserted before these triggers existed.
    public const string V009_MemoryFtsTriggers = """
        CREATE TRIGGER IF NOT EXISTS memory_fts_ai
        AFTER INSERT ON memory_records BEGIN
            INSERT INTO memory_fts(rowid, content) VALUES (NEW.rowid, NEW.content);
        END;

        CREATE TRIGGER IF NOT EXISTS memory_fts_ad
        AFTER DELETE ON memory_records BEGIN
            INSERT INTO memory_fts(memory_fts, rowid, content)
            VALUES ('delete', OLD.rowid, OLD.content);
        END;

        CREATE TRIGGER IF NOT EXISTS memory_fts_au
        AFTER UPDATE ON memory_records
        WHEN NEW.content != OLD.content OR NEW.is_deleted != OLD.is_deleted
        BEGIN
            INSERT INTO memory_fts(memory_fts, rowid, content)
            VALUES ('delete', OLD.rowid, OLD.content);
            INSERT INTO memory_fts(rowid, content)
            VALUES (NEW.rowid, CASE WHEN NEW.is_deleted = 1 THEN '' ELSE NEW.content END);
        END;

        INSERT INTO memory_fts(memory_fts) VALUES ('rebuild');
        """;

    // V010 — PHASE 2: Workflow compensation log (tracks compensation attempts for failed workflows)
    public const string V010_WorkflowCompensation = """
        CREATE TABLE IF NOT EXISTS workflow_compensation_log (
            run_id                  TEXT PRIMARY KEY,
            compensation_reason     TEXT NOT NULL,
            compensation_log_json   TEXT NOT NULL,
            compensated_at          TEXT NOT NULL,
            FOREIGN KEY (run_id) REFERENCES workflow_runs(id)
        );
        CREATE INDEX IF NOT EXISTS idx_comp_compensated_at ON workflow_compensation_log(compensated_at);
        """;

    // V011 — PHASE 3: Enhanced scheduling with holiday calendar and weekend skipping
    public const string V011_EnhancedScheduling = """
        ALTER TABLE schedules ADD COLUMN holiday_calendar TEXT;
        ALTER TABLE schedules ADD COLUMN skip_weekends INTEGER NOT NULL DEFAULT 0;
        """;

    // V012 — PHASE 3: Plugin marketplace metadata columns
    public const string V012_PluginMarketplaceMetadata = """
        ALTER TABLE plugins ADD COLUMN marketplace_source TEXT;
        ALTER TABLE plugins ADD COLUMN author TEXT;
        ALTER TABLE plugins ADD COLUMN description TEXT;
        ALTER TABLE plugins ADD COLUMN icon_url TEXT;
        ALTER TABLE plugins ADD COLUMN last_updated_at TEXT;
        """;

    // V013 — PHASE 4: Conversational turns and entity memory (IFC-CM-01/02)
    public const string V013_ConversationalMemory = """

        CREATE TABLE IF NOT EXISTS conversation_turns (
            id TEXT PRIMARY KEY,
            session_id TEXT NOT NULL,
            role TEXT NOT NULL,
            content TEXT NOT NULL,
            timestamp TEXT NOT NULL,
            turn_index INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_conv_session ON conversation_turns(session_id);
        CREATE INDEX IF NOT EXISTS idx_conv_session_idx ON conversation_turns(session_id, turn_index);

        CREATE TABLE IF NOT EXISTS entity_memory (
            session_id TEXT NOT NULL,
            key TEXT NOT NULL,
            value TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            PRIMARY KEY (session_id, key)
        );
        """;

    // V014 — PHASE 4: Smart notification rules and DND settings (IFC-NS-01)
    public const string V014_SmartNotifications = """
        CREATE TABLE IF NOT EXISTS notification_rules (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            trigger_type TEXT NOT NULL,
            condition_expr TEXT,
            message TEXT NOT NULL,
            delivery_mode INTEGER NOT NULL DEFAULT 3,
            priority TEXT NOT NULL DEFAULT 'Normal',
            is_enabled INTEGER NOT NULL DEFAULT 1,
            cooldown_minutes INTEGER NOT NULL DEFAULT 5,
            last_fired_at TEXT,
            created_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS dnd_settings (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            is_active INTEGER NOT NULL DEFAULT 0,
            schedule_start_hour INTEGER NOT NULL DEFAULT 22,
            schedule_end_hour INTEGER NOT NULL DEFAULT 7,
            updated_at TEXT NOT NULL
        );
        INSERT OR IGNORE INTO dnd_settings (id, is_active, schedule_start_hour, schedule_end_hour, updated_at)
        VALUES (1, 0, 22, 7, datetime('now'));
        """;

    // V015 — PHASE 4: User-defined workflow recipes (IFC-WF-UserWorkflows)
    public const string V015_UserWorkflowRecipes = """
        CREATE TABLE IF NOT EXISTS user_workflow_recipes (
            id           TEXT PRIMARY KEY,
            name         TEXT NOT NULL,
            trigger_phrase TEXT NOT NULL,
            steps_json   TEXT NOT NULL,
            is_enabled   INTEGER NOT NULL DEFAULT 1,
            created_at   TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_workflow_trigger ON user_workflow_recipes(trigger_phrase);
        """;

    // V016 — PHASE 6: Embedding vectors for semantic memory (ADR-027)
    public const string V016_EmbeddingVectors = """
        CREATE TABLE IF NOT EXISTS embedding_vectors (
            memory_record_id TEXT PRIMARY KEY,
            embedding_blob BLOB NOT NULL,
            embedding_model TEXT NOT NULL,
            dimension_size INTEGER NOT NULL,
            created_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_embedding_model ON embedding_vectors(embedding_model);
        """;

    // V017 — PHASE 7.2: Conversation threads and turn relationships (ADR-025)
    public const string V017_ConversationThreading = """
        -- Conversation threads: hierarchical conversation structure
        CREATE TABLE IF NOT EXISTS conversation_threads (
            thread_id TEXT PRIMARY KEY,
            parent_thread_id TEXT,
            root_thread_id TEXT NOT NULL,
            branch_point_turn_id TEXT,
            session_id TEXT NOT NULL,
            topic TEXT,
            created_at INTEGER NOT NULL,
            last_activity_at INTEGER NOT NULL,
            is_active INTEGER NOT NULL DEFAULT 1,
            FOREIGN KEY(parent_thread_id) REFERENCES conversation_threads(thread_id) ON DELETE SET NULL
        );
        CREATE INDEX IF NOT EXISTS idx_threads_parent ON conversation_threads(parent_thread_id);
        CREATE INDEX IF NOT EXISTS idx_threads_root ON conversation_threads(root_thread_id);
        CREATE INDEX IF NOT EXISTS idx_threads_session ON conversation_threads(session_id);
        CREATE INDEX IF NOT EXISTS idx_threads_activity ON conversation_threads(last_activity_at);

        -- Turn relationships: links between conversation turns
        CREATE TABLE IF NOT EXISTS turn_relationships (
            relationship_id TEXT PRIMARY KEY,
            source_turn_id TEXT NOT NULL,
            target_turn_id TEXT NOT NULL,
            relationship_type TEXT NOT NULL,  -- 'follow_up', 'clarification', 'reference', 'correction', 'continuation'
            confidence REAL NOT NULL DEFAULT 1.0,
            created_at INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_relationships_source ON turn_relationships(source_turn_id);
        CREATE INDEX IF NOT EXISTS idx_relationships_target ON turn_relationships(target_turn_id);
        CREATE INDEX IF NOT EXISTS idx_relationships_type ON turn_relationships(relationship_type);

        -- Session groups: cluster related sessions by topic
        CREATE TABLE IF NOT EXISTS session_groups (
            group_id TEXT PRIMARY KEY,
            group_name TEXT NOT NULL,
            topic_signature TEXT,
            created_at INTEGER NOT NULL,
            last_updated_at INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_session_groups_topic ON session_groups(topic_signature);

        -- Session group membership
        CREATE TABLE IF NOT EXISTS session_group_members (
            group_id TEXT NOT NULL,
            session_id TEXT NOT NULL,
            similarity_score REAL NOT NULL DEFAULT 1.0,
            added_at INTEGER NOT NULL,
            PRIMARY KEY(group_id, session_id),
            FOREIGN KEY(group_id) REFERENCES session_groups(group_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS idx_group_members_session ON session_group_members(session_id);
        """;

    // V018 — PHASE 8.1: Field-level encryption metadata (ADR-030: Memory Privacy & Security)
    public const string V018_EncryptionMetadata = """
        -- Add encryption flag to memory_records
        ALTER TABLE memory_records ADD COLUMN is_encrypted INTEGER NOT NULL DEFAULT 0;
        CREATE INDEX IF NOT EXISTS idx_memory_encrypted ON memory_records(is_encrypted);
        """;

    // V019 — PHASE 8.2: Memory access control grants (ADR-030: Memory Privacy & Security)
    public const string V019_AccessControl = """
        -- Access grants for fine-grained memory authorization
        CREATE TABLE IF NOT EXISTS memory_access_grants (
            id              INTEGER PRIMARY KEY AUTOINCREMENT,
            capability_id   TEXT NOT NULL,
            max_tier        TEXT NOT NULL,
            granted_at      TEXT NOT NULL,
            expires_at      TEXT,
            grant_type      TEXT NOT NULL,
            granted_by      TEXT NOT NULL,
            UNIQUE(capability_id)
        );
        CREATE INDEX IF NOT EXISTS idx_access_capability ON memory_access_grants(capability_id);
        CREATE INDEX IF NOT EXISTS idx_access_expires ON memory_access_grants(expires_at);
        """;

    // V020 — PHASE 8.3: Memory audit log (ADR-030: Memory Privacy & Security)
    public const string V020_AuditLog = """
        -- Append-only audit log for all memory operations
        CREATE TABLE IF NOT EXISTS memory_audit_log (
            id                    INTEGER PRIMARY KEY AUTOINCREMENT,
            audit_id              TEXT NOT NULL UNIQUE,
            timestamp             TEXT NOT NULL,
            event_type            TEXT NOT NULL,
            capability_id         TEXT NOT NULL,
            record_id             TEXT,
            privacy_tier          TEXT,
            success               INTEGER NOT NULL,
            denial_reason         TEXT,
            additional_data       TEXT,
            is_security_relevant  INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS idx_audit_timestamp ON memory_audit_log(timestamp);
        CREATE INDEX IF NOT EXISTS idx_audit_record ON memory_audit_log(record_id);
        CREATE INDEX IF NOT EXISTS idx_audit_capability ON memory_audit_log(capability_id);
        CREATE INDEX IF NOT EXISTS idx_audit_security ON memory_audit_log(is_security_relevant, timestamp);
        CREATE INDEX IF NOT EXISTS idx_audit_event_type ON memory_audit_log(event_type);
        """;

    // V021 — PHASE 8.4: Consent management (ADR-030: Memory Privacy & Security, GDPR/CCPA compliance)
    public const string V021_ConsentManagement = """
        -- User consent tracking with versioning
        CREATE TABLE IF NOT EXISTS memory_consents (
            id                  INTEGER PRIMARY KEY AUTOINCREMENT,
            consent_id          TEXT NOT NULL UNIQUE,
            user_id             TEXT NOT NULL,
            purpose             TEXT NOT NULL,
            scope               TEXT NOT NULL,
            granted_at          TEXT NOT NULL,
            expires_at          TEXT,
            withdrawn_at        TEXT,
            withdrawal_reason   TEXT,
            is_active           INTEGER NOT NULL DEFAULT 1,
            version             INTEGER NOT NULL DEFAULT 1
        );
        CREATE INDEX IF NOT EXISTS idx_consent_user ON memory_consents(user_id);
        CREATE INDEX IF NOT EXISTS idx_consent_purpose ON memory_consents(user_id, purpose);
        CREATE INDEX IF NOT EXISTS idx_consent_active ON memory_consents(user_id, is_active);
        CREATE INDEX IF NOT EXISTS idx_consent_expires ON memory_consents(expires_at);
        """;

    // V022 — PHASE 10: Convert memory sensitivity from TEXT to INTEGER for proper comparison
    // Maps: Internal=0, Sensitive=1, CloudExcluded=2, PrivacyCritical=3
    // This migration converts all existing string values to their integer equivalents
    public const string V022_SensitivityToInteger = """
        -- Convert existing TEXT sensitivity values to INTEGER
        -- SQLite UPDATE with CAST to ensure values are stored as INTEGER type
        UPDATE memory_records SET sensitivity = 
            CAST(CASE sensitivity
                WHEN 'Internal' THEN 0
                WHEN 'Sensitive' THEN 1
                WHEN 'CloudExcluded' THEN 2
                WHEN 'PrivacyCritical' THEN 3
                ELSE 0
            END AS INTEGER)
        WHERE typeof(sensitivity) = 'text';
        """;

    // V023 — PHASE 11: Notification delivery history and retry tracking
    public const string V023_NotificationHistory = """
        CREATE TABLE IF NOT EXISTS notification_history (
            id                  INTEGER PRIMARY KEY AUTOINCREMENT,
            notification_id     TEXT NOT NULL,              -- correlation ID for this notification
            rule_id             TEXT NOT NULL,              -- which rule triggered this
            rule_name           TEXT NOT NULL,
            trigger_type        TEXT NOT NULL,
            channel             TEXT NOT NULL,              -- Toast, Tray, Voice, Log
            status              TEXT NOT NULL,              -- Delivered, Failed, Suppressed, Retrying
            message             TEXT NOT NULL,
            context             TEXT,
            error_message       TEXT,
            retry_count         INTEGER NOT NULL DEFAULT 0,
            scheduled_at        TEXT NOT NULL,
            delivered_at        TEXT,
            created_at          TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_notif_history_rule ON notification_history(rule_id);
        CREATE INDEX IF NOT EXISTS idx_notif_history_status ON notification_history(status);
        CREATE INDEX IF NOT EXISTS idx_notif_history_created ON notification_history(created_at);
        CREATE INDEX IF NOT EXISTS idx_notif_history_correlation ON notification_history(notification_id);
        """;

    // V025 — PHASE 11: Reminder category and priority support
    public const string V025_ReminderCategoryPriority = """
        ALTER TABLE schedules ADD COLUMN category TEXT;
        ALTER TABLE schedules ADD COLUMN priority TEXT;
        CREATE INDEX IF NOT EXISTS idx_schedules_category ON schedules(category);
        CREATE INDEX IF NOT EXISTS idx_schedules_priority ON schedules(priority);
        """;

    // V026 — Dashboard analytics: system health timeline (read/written by DashboardAnalyticsService)
    public const string V026_SystemHealthSnapshots = """
        CREATE TABLE IF NOT EXISTS system_health_snapshots (
            id                   INTEGER PRIMARY KEY AUTOINCREMENT,
            snapshot_at          TEXT NOT NULL,
            cpu_usage_percent    REAL,
            memory_usage_percent REAL,
            disk_usage_percent   REAL,
            battery_percent      INTEGER,
            active_processes     INTEGER NOT NULL DEFAULT 0,
            network_connected    INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS idx_health_snapshot_at ON system_health_snapshots(snapshot_at);
        """;

    // V027 — Dashboard analytics tables (read/written by DashboardAnalyticsService)
    public const string V027_DashboardAnalytics = """
        CREATE TABLE IF NOT EXISTS command_history (
            id                INTEGER PRIMARY KEY AUTOINCREMENT,
            command_text      TEXT,
            capability_id     TEXT,
            status            TEXT,
            executed_at       TEXT NOT NULL,
            execution_time_ms REAL,
            user_session_id   TEXT,
            error_message     TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_command_history_executed ON command_history(executed_at);

        CREATE TABLE IF NOT EXISTS capability_usage_stats (
            capability_id          TEXT PRIMARY KEY,
            display_name           TEXT,
            total_invocations      INTEGER NOT NULL DEFAULT 0,
            successful_invocations INTEGER NOT NULL DEFAULT 0,
            failed_invocations     INTEGER NOT NULL DEFAULT 0,
            denied_invocations     INTEGER NOT NULL DEFAULT 0,
            avg_execution_time_ms  REAL NOT NULL DEFAULT 0,
            last_used_at           TEXT,
            first_used_at          TEXT
        );

        CREATE TABLE IF NOT EXISTS daily_activity_summary (
            date                     TEXT PRIMARY KEY,
            total_commands           INTEGER NOT NULL DEFAULT 0,
            successful_commands      INTEGER NOT NULL DEFAULT 0,
            unique_capabilities_used INTEGER NOT NULL DEFAULT 0,
            avg_response_time_ms     REAL NOT NULL DEFAULT 0,
            peak_hour                INTEGER,
            most_used_capability     TEXT
        );

        CREATE TABLE IF NOT EXISTS plugin_performance (
            plugin_id            TEXT PRIMARY KEY,
            plugin_name          TEXT,
            total_calls          INTEGER NOT NULL DEFAULT 0,
            avg_response_time_ms REAL NOT NULL DEFAULT 0,
            error_count          INTEGER NOT NULL DEFAULT 0,
            last_error           TEXT,
            last_called_at       TEXT,
            enabled              INTEGER NOT NULL DEFAULT 1
        );
        """;

    // V028 — F38: the 22:00–07:00 quiet window was applied by default, yet nothing lets the
    // user see or change it (DND is not exposed), so notifications were silently suppressed
    // every night. No code path ever wrote these columns, so a row still at 22/7 is the
    // untouched default. Equal hours mean "no schedule". Manual DND is unaffected.
    public const string V028_DndScheduleOffByDefault = """
        UPDATE dnd_settings
        SET schedule_start_hour = 0, schedule_end_hour = 0, updated_at = datetime('now')
        WHERE id = 1 AND schedule_start_hour = 22 AND schedule_end_hour = 7;
        """;
}
