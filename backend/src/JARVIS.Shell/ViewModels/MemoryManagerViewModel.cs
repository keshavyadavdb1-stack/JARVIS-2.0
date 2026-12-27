using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.MemoryAndKnowledge;
using JARVIS.MemoryAndKnowledge.Analytics;
using JARVIS.MemoryAndKnowledge.KnowledgeGraph;
using JARVIS.MemoryAndKnowledge.Security;
using Microsoft.Extensions.Logging;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace JARVIS.Shell.ViewModels;

/// <summary>
/// ViewModel for Memory Manager UI (Phase 6-11 Complete)
/// Provides search, browse, inspect, and delete operations for:
/// - Memory records (MemoryRepository)
/// - Knowledge graph nodes and edges (KnowledgeGraphRepository)
/// - Phase 8: Security features (encryption, consent, PII detection)
/// - Phase 9: Semantic search with real embeddings
/// - Phase 10: Performance cache & PII redaction UI
/// - Phase 11: Memory analytics & visualization
/// </summary>
public sealed class MemoryManagerViewModel : INotifyPropertyChanged
{
    private readonly MemoryRepository _memoryRepo;
    private readonly KnowledgeGraphRepository _knowledgeGraphRepo;
    private readonly IMemoryRetrieve? _memoryRetriever;
    private readonly IMemoryGovernance? _memoryGovernance;
    private readonly IMemoryConsent? _consentService;
    private readonly IMemoryPIIDetector? _piiDetector;
    private readonly IMemoryAnalytics? _analytics;
    private readonly ILogger<MemoryManagerViewModel> _logger;

    private string _searchQuery = string.Empty;
    private string _selectedTab = "Memories";
    private bool _isSearching;
    private bool _useSemanticSearch;
    private MemoryRecord? _selectedMemory;
    private GraphNode? _selectedNode;
    private string _filterRecordType = "All";
    private string _filterSensitivity = "All";
    private DateTime? _filterDateFrom;
    private DateTime? _filterDateTo;
    private string _statusMessage = "Ready";
    private string? _piiWarning;
    private bool _showEncryptedOnly;
    
    // Phase 11: Analytics properties
    private int _totalMemories;
    private int _encryptedMemories;
    private int _semanticMemories;
    private string? _mostCommonType;
    private bool _isLoadingAnalytics;

    public MemoryManagerViewModel(
        MemoryRepository memoryRepo,
        KnowledgeGraphRepository knowledgeGraphRepo,
        ILogger<MemoryManagerViewModel> logger,
        IMemoryRetrieve? memoryRetriever = null,
        IMemoryGovernance? memoryGovernance = null,
        IMemoryConsent? consentService = null,
        IMemoryPIIDetector? piiDetector = null,
        IMemoryAnalytics? analytics = null)
    {
        _memoryRepo = memoryRepo;
        _knowledgeGraphRepo = knowledgeGraphRepo;
        _memoryRetriever = memoryRetriever;
        _memoryGovernance = memoryGovernance;
        _consentService = consentService;
        _piiDetector = piiDetector;
        _analytics = analytics;
        _logger = logger;

        SearchCommand = new RelayCommand(async () => await SearchAsync());
        ClearSearchCommand = new RelayCommand(ClearSearch);
        DeleteMemoryCommand = new RelayCommand(async () => await DeleteMemoryAsync(SelectedMemory));
        DeleteNodeCommand = new RelayCommand(async () => await DeleteNodeAsync(SelectedNode));
        ViewMemoryDetailsCommand = new RelayCommand(() => ViewMemoryDetails(SelectedMemory));
        ViewNodeDetailsCommand = new RelayCommand(() => ViewNodeDetails(SelectedNode));
        RefreshCommand = new RelayCommand(async () => await RefreshCurrentViewAsync());
        ExportMemoriesCommand = new RelayCommand(async () => await ExportMemoriesAsync());
        
        // Phase 8 & 9 Commands
        EditMemoryCommand = new RelayCommand(async () => await EditMemoryAsync(SelectedMemory));
        CheckPIICommand = new RelayCommand(async () => await CheckPIIAsync(SelectedMemory));
        RedactPIICommand = new RelayCommand(async () => await RedactPIIAsync(SelectedMemory)); // Phase 10
        ViewConsentCommand = new RelayCommand(async () => await ViewConsentStatusAsync());
        
        // Phase 11: Analytics Command
        LoadAnalyticsCommand = new RelayCommand(async () => await LoadAnalyticsAsync());
        ToggleEncryptionFilterCommand = new RelayCommand(() => ShowEncryptedOnly = !ShowEncryptedOnly);

        // Load initial data
        _ = LoadInitialDataAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // ── Observable Collections ────────────────────────────────────────────

    public ObservableCollection<MemoryRecord> MemoryRecords { get; } = new();
    public ObservableCollection<GraphNode> KnowledgeGraphNodes { get; } = new();
    public ObservableCollection<GraphEdge> KnowledgeGraphEdges { get; } = new();

    // ── Filter Options ────────────────────────────────────────────────────

    public ObservableCollection<string> RecordTypes { get; } = new()
    {
        "All",
        "Task",
        "Conversation",
        "Entity",
        "Event",
        "UserPreference"
    };

    public ObservableCollection<string> SensitivityLevels { get; } = new()
    {
        "All",
        "Internal",
        "Sensitive",
        "CloudExcluded",
        "PrivacyCritical"
    };

    public ObservableCollection<string> NodeTypes { get; } = new()
    {
        "All",
        "Entity",
        "Concept",
        "Event",
        "UserPreference",
        "Task"
    };

    // ── Properties ────────────────────────────────────────────────────────

    public bool UseSemanticSearch
    {
        get => _useSemanticSearch;
        set
        {
            if (_useSemanticSearch != value)
            {
                _useSemanticSearch = value;
                OnPropertyChanged();
                StatusMessage = value ? "Semantic search enabled (Phase 9)" : "Text search enabled";
            }
        }
    }

    public bool ShowEncryptedOnly
    {
        get => _showEncryptedOnly;
        set
        {
            if (_showEncryptedOnly != value)
            {
                _showEncryptedOnly = value;
                OnPropertyChanged();
                _ = RefreshCurrentViewAsync();
            }
        }
    }

    public string? PIIWarning
    {
        get => _piiWarning;
        set
        {
            if (_piiWarning != value)
            {
                _piiWarning = value;
                OnPropertyChanged();
            }
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (_searchQuery != value)
            {
                _searchQuery = value;
                OnPropertyChanged();
            }
        }
    }

    public string SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (_selectedTab != value)
            {
                _selectedTab = value;
                OnPropertyChanged();
                _ = RefreshCurrentViewAsync();
            }
        }
    }

    public bool IsSearching
    {
        get => _isSearching;
        set
        {
            if (_isSearching != value)
            {
                _isSearching = value;
                OnPropertyChanged();
            }
        }
    }

    public MemoryRecord? SelectedMemory
    {
        get => _selectedMemory;
        set
        {
            if (_selectedMemory != value)
            {
                _selectedMemory = value;
                OnPropertyChanged();
            }
        }
    }

    public GraphNode? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (_selectedNode != value)
            {
                _selectedNode = value;
                OnPropertyChanged();
                if (value != null)
                {
                    _ = LoadNodeEdgesAsync(value.Id);
                }
            }
        }
    }

    public string FilterRecordType
    {
        get => _filterRecordType;
        set
        {
            if (_filterRecordType != value)
            {
                _filterRecordType = value;
                OnPropertyChanged();
            }
        }
    }

    public string FilterSensitivity
    {
        get => _filterSensitivity;
        set
        {
            if (_filterSensitivity != value)
            {
                _filterSensitivity = value;
                OnPropertyChanged();
            }
        }
    }

    public DateTime? FilterDateFrom
    {
        get => _filterDateFrom;
        set
        {
            if (_filterDateFrom != value)
            {
                _filterDateFrom = value;
                OnPropertyChanged();
            }
        }
    }

    public DateTime? FilterDateTo
    {
        get => _filterDateTo;
        set
        {
            if (_filterDateTo != value)
            {
                _filterDateTo = value;
                OnPropertyChanged();
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (_statusMessage != value)
            {
                _statusMessage = value;
                OnPropertyChanged();
            }
        }
    }

    // Phase 11: Analytics Properties
    public int TotalMemories
    {
        get => _totalMemories;
        set
        {
            if (_totalMemories != value)
            {
                _totalMemories = value;
                OnPropertyChanged();
            }
        }
    }

    public int EncryptedMemories
    {
        get => _encryptedMemories;
        set
        {
            if (_encryptedMemories != value)
            {
                _encryptedMemories = value;
                OnPropertyChanged();
            }
        }
    }

    public int SemanticMemories
    {
        get => _semanticMemories;
        set
        {
            if (_semanticMemories != value)
            {
                _semanticMemories = value;
                OnPropertyChanged();
            }
        }
    }

    public string? MostCommonType
    {
        get => _mostCommonType;
        set
        {
            if (_mostCommonType != value)
            {
                _mostCommonType = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsLoadingAnalytics
    {
        get => _isLoadingAnalytics;
        set
        {
            if (_isLoadingAnalytics != value)
            {
                _isLoadingAnalytics = value;
                OnPropertyChanged();
            }
        }
    }

    // ── Commands ──────────────────────────────────────────────────────────

    public ICommand SearchCommand { get; }
    public ICommand ClearSearchCommand { get; }
    public ICommand DeleteMemoryCommand { get; }
    public ICommand DeleteNodeCommand { get; }
    public ICommand ViewMemoryDetailsCommand { get; }
    public ICommand ViewNodeDetailsCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand ExportMemoriesCommand { get; }
    
    // Phase 8 & 9 Commands
    public ICommand EditMemoryCommand { get; }
    public ICommand CheckPIICommand { get; }
    public ICommand RedactPIICommand { get; } // Phase 10
    public ICommand ViewConsentCommand { get; }
    public ICommand ToggleEncryptionFilterCommand { get; }
    
    // Phase 11: Analytics Command
    public ICommand LoadAnalyticsCommand { get; }

    // ── Search & Filter Operations ────────────────────────────────────────

    private async Task SearchAsync()
    {
        try
        {
            IsSearching = true;
            StatusMessage = "Searching...";

            if (SelectedTab == "Memories")
            {
                await SearchMemoriesAsync();
            }
            else if (SelectedTab == "KnowledgeGraph")
            {
                await SearchKnowledgeGraphAsync();
            }

            StatusMessage = $"Found {(SelectedTab == "Memories" ? MemoryRecords.Count : KnowledgeGraphNodes.Count)} results";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Search failed");
            StatusMessage = $"Search failed: {ex.Message}";
        }
        finally
        {
            IsSearching = false;
        }
    }

    private async Task SearchMemoriesAsync()
    {
        // Phase 9: Use semantic search if enabled and retriever available
        if (UseSemanticSearch && _memoryRetriever != null && !string.IsNullOrWhiteSpace(SearchQuery))
        {
            await SearchMemoriesSemanticAsync();
            return;
        }

        // Fallback to repository search
        var query = new MemoryRetrievalQuery
        {
            Query = string.IsNullOrWhiteSpace(SearchQuery) ? "" : SearchQuery,
            MaxResults = 100,
            CorrelationId = new CorrelationId(Guid.NewGuid()),
            Deadline = TimeSpan.FromSeconds(30),
            SensitivityCeiling = FilterSensitivity == "All"
                ? PrivacyTier.PrivacyCritical
                : Enum.Parse<PrivacyTier>(FilterSensitivity),
            NotOlderThan = FilterDateFrom,
            SourceFilter = Array.Empty<MemoryRecordType>()
        };

        if (FilterRecordType != "All" && Enum.TryParse<MemoryRecordType>(FilterRecordType, out var recordType))
        {
            query = query with { SourceFilter = new[] { recordType } };
        }

        var results = await _memoryRepo.SearchAsync(query);

        // Apply date range filter if specified
        if (FilterDateTo.HasValue)
        {
            results = results.Where(r => r.CreatedAt <= FilterDateTo.Value).ToList().AsReadOnly();
        }

        System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            MemoryRecords.Clear();
            foreach (var record in results)
            {
                MemoryRecords.Add(record);
            }
        });
    }

    private async Task SearchMemoriesSemanticAsync()
    {
        if (_memoryRetriever == null) return;

        var query = new MemoryRetrievalQuery
        {
            Query = SearchQuery,
            MaxResults = 100,
            CorrelationId = new CorrelationId(Guid.NewGuid()),
            Deadline = TimeSpan.FromSeconds(30),
            SensitivityCeiling = FilterSensitivity == "All"
                ? PrivacyTier.PrivacyCritical
                : Enum.Parse<PrivacyTier>(FilterSensitivity),
            NotOlderThan = FilterDateFrom,
            SourceFilter = Array.Empty<MemoryRecordType>()
        };

        if (FilterRecordType != "All" && Enum.TryParse<MemoryRecordType>(FilterRecordType, out var recordType))
        {
            query = query with { SourceFilter = new[] { recordType } };
        }

        var result = await _memoryRetriever.RetrieveAsync(query);

        // Apply date range filter if specified
        var filtered = result.Candidates;
        if (FilterDateTo.HasValue)
        {
            filtered = filtered.Where(r => r.CreatedAt <= FilterDateTo.Value).ToList();
        }

        System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            MemoryRecords.Clear();
            foreach (var record in filtered)
            {
                MemoryRecords.Add(record);
            }
        });

        StatusMessage = result.IsPartialSource 
            ? $"Found {filtered.Count} results (partial - some sources unavailable)" 
            : $"Found {filtered.Count} results (semantic search)";
    }

    private async Task SearchKnowledgeGraphAsync()
    {
        if (string.IsNullOrWhiteSpace(SearchQuery))
        {
            // Load all nodes of selected type
            var allNodes = FilterRecordType == "All"
                ? await LoadAllNodesAsync()
                : await _knowledgeGraphRepo.GetNodesByTypeAsync(FilterRecordType);

            Application.Current.Dispatcher.Invoke(() =>
            {
                KnowledgeGraphNodes.Clear();
                foreach (var node in allNodes)
                {
                    KnowledgeGraphNodes.Add(node);
                }
            });
        }
        else
        {
            // Search by label
            var results = await _knowledgeGraphRepo.SearchNodesByLabelAsync(SearchQuery);

            // Filter by type if specified
            if (FilterRecordType != "All")
            {
                results = results.Where(n => n.Type == FilterRecordType).ToList();
            }

            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                KnowledgeGraphNodes.Clear();
                foreach (var node in results)
                {
                    KnowledgeGraphNodes.Add(node);
                }
            });
        }
    }

    private async Task<List<GraphNode>> LoadAllNodesAsync()
    {
        var allNodes = new List<GraphNode>();
        foreach (var type in NodeTypes.Where(t => t != "All"))
        {
            var nodes = await _knowledgeGraphRepo.GetNodesByTypeAsync(type);
            allNodes.AddRange(nodes);
        }
        return allNodes.OrderByDescending(n => n.CreatedAt).Take(100).ToList();
    }

    private void ClearSearch()
    {
        SearchQuery = string.Empty;
        FilterRecordType = "All";
        FilterSensitivity = "All";
        FilterDateFrom = null;
        FilterDateTo = null;

        MemoryRecords.Clear();
        KnowledgeGraphNodes.Clear();
        KnowledgeGraphEdges.Clear();

        StatusMessage = "Filters cleared";
    }

    // ── CRUD Operations ───────────────────────────────────────────────────

    private async Task DeleteMemoryAsync(MemoryRecord? record)
    {
        if (record == null) return;

        var result = MessageBox.Show(
            $"Delete memory record?\n\nID: {record.RecordId}\nContent: {record.Content.Substring(0, Math.Min(100, record.Content.Length))}...",
            "Confirm Delete",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes)
        {
            try
            {
                if (_memoryGovernance is null)
                {
                    StatusMessage = "Memory deletion is unavailable.";
                    return;
                }

                var deletion = await _memoryGovernance.DeleteAsync(new MemorySelector { RecordId = record.RecordId });
                if (!deletion.Complete)
                {
                    StatusMessage = deletion.FailureDetail ?? "Memory deletion is incomplete.";
                    return;
                }
                System.Windows.Application.Current.Dispatcher.Invoke(() => MemoryRecords.Remove(record));
                StatusMessage = $"Deleted memory {record.RecordId}";
                _logger.LogInformation("Deleted memory record {RecordId}", record.RecordId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to delete memory {RecordId}", record.RecordId);
                StatusMessage = $"Delete failed: {ex.Message}";
                MessageBox.Show($"Failed to delete: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private async Task DeleteNodeAsync(GraphNode? node)
    {
        if (node == null) return;

        var result = MessageBox.Show(
            $"Delete knowledge graph node?\n\nID: {node.Id}\nType: {node.Type}\nLabel: {node.Label}",
            "Confirm Delete",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes)
        {
            try
            {
                await _knowledgeGraphRepo.DeleteNodeAsync(node.Id);
                System.Windows.Application.Current.Dispatcher.Invoke(() => KnowledgeGraphNodes.Remove(node));
                StatusMessage = $"Deleted node {node.Id}";
                _logger.LogInformation("Deleted knowledge graph node {NodeId}", node.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to delete node {NodeId}", node.Id);
                StatusMessage = $"Delete failed: {ex.Message}";
                MessageBox.Show($"Failed to delete: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    // ── Detail Views ──────────────────────────────────────────────────────

    private void ViewMemoryDetails(MemoryRecord? record)
    {
        if (record == null) return;

        SelectedMemory = record;
        StatusMessage = $"Viewing memory {record.RecordId}";
    }

    private void ViewNodeDetails(GraphNode? node)
    {
        if (node == null) return;

        SelectedNode = node;
        StatusMessage = $"Viewing node {node.Id}";
    }

    private async Task LoadNodeEdgesAsync(string nodeId)
    {
        try
        {
            var outgoing = await _knowledgeGraphRepo.GetOutgoingEdgesAsync(nodeId);
            var incoming = await _knowledgeGraphRepo.GetIncomingEdgesAsync(nodeId);

            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                KnowledgeGraphEdges.Clear();
                foreach (var edge in outgoing)
                {
                    KnowledgeGraphEdges.Add(edge);
                }
                foreach (var edge in incoming)
                {
                    KnowledgeGraphEdges.Add(edge);
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load edges for node {NodeId}", nodeId);
        }
    }

    // ── Data Loading ──────────────────────────────────────────────────────

    private async Task LoadInitialDataAsync()
    {
        try
        {
            StatusMessage = "Loading initial data...";
            _logger.LogInformation("[MemoryManager] Starting to load initial data...");

            // Load recent memories
            var recentMemories = await _memoryRepo.SearchAsync(new MemoryRetrievalQuery
            {
                Query = "",
                MaxResults = 50,
                CorrelationId = new CorrelationId(Guid.NewGuid()),
                Deadline = TimeSpan.FromSeconds(30),
                SensitivityCeiling = PrivacyTier.PrivacyCritical,
                SourceFilter = Array.Empty<MemoryRecordType>()
            });

            _logger.LogInformation("[MemoryManager] SearchAsync returned {Count} memories", recentMemories.Count);

            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                MemoryRecords.Clear();
                foreach (var record in recentMemories)
                {
                    MemoryRecords.Add(record);
                    _logger.LogDebug("[MemoryManager] Added record {Id}: {Type}", record.RecordId, record.RecordType);
                }
            });

            StatusMessage = $"Loaded {MemoryRecords.Count} recent memories";
            _logger.LogInformation("[MemoryManager] Load complete. Total in UI: {Count}", MemoryRecords.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load initial data");
            StatusMessage = $"Failed to load data: {ex.Message}";
        }
    }

    private async Task RefreshCurrentViewAsync()
    {
        if (SelectedTab == "Memories")
        {
            await LoadInitialDataAsync();
        }
        else if (SelectedTab == "KnowledgeGraph")
        {
            await SearchKnowledgeGraphAsync();
        }
    }

    // ── Export ────────────────────────────────────────────────────────────

    private async Task ExportMemoriesAsync()
    {
        try
        {
            StatusMessage = "Exporting memories...";

            var saveDialog = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"jarvis_memories_{DateTime.Now:yyyyMMdd_HHmmss}.json",
                DefaultExt = ".json",
                Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*"
            };

            if (JARVIS.Shell.Services.WindowOwnership.ShowDialog(saveDialog) == true)
            {
                var exportData = MemoryRecords.Select(r => new
                {
                    r.RecordId,
                    RecordType = r.RecordType.ToString(),
                    r.Content,
                    Sensitivity = r.SensitivityClassification.ToString(),
                    r.ProvenanceSource,
                    r.Confidence,
                    r.CreatedAt,
                    r.LastConfirmedAt
                }).ToList();

                var json = System.Text.Json.JsonSerializer.Serialize(exportData, new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true
                });

                await System.IO.File.WriteAllTextAsync(saveDialog.FileName, json);

                StatusMessage = $"Exported {MemoryRecords.Count} memories to {saveDialog.FileName}";
                MessageBox.Show($"Successfully exported {MemoryRecords.Count} memories", "Export Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Export failed");
            StatusMessage = $"Export failed: {ex.Message}";
            MessageBox.Show($"Export failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ── Phase 8 & 9: Enhanced Operations ──────────────────────────────────

    private async Task EditMemoryAsync(MemoryRecord? record)
    {
        if (record == null || _memoryGovernance == null) return;

        // Simple inline edit dialog (in production, use a proper dialog window)
        var dialog = new System.Windows.Window
        {
            Title = "Edit Memory Content",
            Width = 500,
            Height = 300,
            WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 30, 30))
        };
        JARVIS.Shell.Services.WindowOwnership.AttachToMain(dialog);

        var textBox = new System.Windows.Controls.TextBox
        {
            Text = record.Content,
            TextWrapping = System.Windows.TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            Margin = new System.Windows.Thickness(10)
        };

        var saveButton = new System.Windows.Controls.Button
        {
            Content = "Save",
            Width = 80,
            Height = 30,
            Margin = new System.Windows.Thickness(10)
        };

        saveButton.Click += async (s, e) =>
        {
            try
            {
                var correctionResult = await _memoryGovernance.CorrectAsync(record.RecordId, textBox.Text);
                if (correctionResult.Complete)
                {
                    StatusMessage = $"Updated memory {record.RecordId}";
                    await RefreshCurrentViewAsync();
                    dialog.Close();
                }
                else
                {
                    MessageBox.Show("Failed to update memory", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to edit memory {RecordId}", record.RecordId);
                MessageBox.Show($"Failed to update: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        };

        var panel = new System.Windows.Controls.StackPanel();
        panel.Children.Add(textBox);
        panel.Children.Add(saveButton);

        dialog.Content = panel;
        dialog.ShowDialog();
    }

    private async Task CheckPIIAsync(MemoryRecord? record)
    {
        if (record == null || _piiDetector == null) return;

        try
        {
            var result = await _piiDetector.DetectAsync(record.Content, record.SensitivityClassification);

            if (result.ContainsPII && result.Matches.Any())
            {
                var piiTypes = string.Join(", ", result.Matches.Select(p => p.Type.ToString()));
                PIIWarning = $"⚠️ PII Detected: {piiTypes}";
                
                var detailMessage = string.Join("\n", result.Matches.Select(p => 
                    $"- {p.Type}: \"{p.MatchedText}\" (at position {p.StartIndex})"));

                MessageBox.Show(
                    $"Personally Identifiable Information detected:\n\n{detailMessage}\n\n" +
                    $"Recommended tier: {result.RecommendedTier}\n" +
                    $"Should upgrade: {(result.ShouldUpgradeTier ? "Yes" : "No")}\n\n" +
                    $"Consider encrypting or removing this memory.",
                    "PII Warning",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            else
            {
                PIIWarning = null;
                MessageBox.Show("No PII detected in this memory.", "PII Check", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PII detection failed for {RecordId}", record.RecordId);
            MessageBox.Show($"PII check failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task RedactPIIAsync(MemoryRecord? record)
    {
        if (record == null || _piiDetector == null) return;

        try
        {
            // First detect PII
            var result = await _piiDetector.DetectAsync(record.Content, record.SensitivityClassification);

            if (!result.ContainsPII || !result.Matches.Any())
            {
                MessageBox.Show("No PII found to redact.", "PII Redaction", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Show redaction options dialog
            var dialogResult = MessageBox.Show(
                $"Found {result.Matches.Count} PII match(es) in this memory.\n\n" +
                $"Types: {string.Join(", ", result.Matches.Select(p => p.Type))}\n\n" +
                $"Redaction will replace PII with placeholders (e.g., [REDACTED_SSN]).\n\n" +
                $"This action will update the memory content. Continue?",
                "Confirm PII Redaction",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (dialogResult != MessageBoxResult.Yes)
            {
                return;
            }

            // Redact PII
            var redactedContent = await _piiDetector.RedactPIIAsync(record.Content, RedactionMode.Placeholder);

            // Update record content
            await _memoryRepo.UpdateContentAsync(record.RecordId, redactedContent);

            // Refresh UI
            await RefreshCurrentViewAsync();

            PIIWarning = null;
            StatusMessage = $"PII redacted successfully from memory {record.RecordId}";
            
            MessageBox.Show(
                $"PII redaction complete.\n\n" +
                $"Redacted {result.Matches.Count} PII match(es).\n\n" +
                $"Original content has been replaced with placeholders.",
                "PII Redaction Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PII redaction failed for {RecordId}", record?.RecordId);
            MessageBox.Show($"PII redaction failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task ViewConsentStatusAsync()
    {
        if (_consentService == null) return;

        try
        {
            // In production, get actual user ID from auth context
            var userId = "current-user";
            
            var purposes = new[]
            {
                ConsentPurpose.StoreConversationHistory,
                ConsentPurpose.StorePreferences,
                ConsentPurpose.StorePersonalMemory,
                ConsentPurpose.StoreEpisodicMemory,
                ConsentPurpose.ProcessForImprovements,
                ConsentPurpose.ShareWithThirdParty,
                ConsentPurpose.Analytics,
                ConsentPurpose.CloudProcessing
            };

            var statusLines = new List<string>();
            foreach (var purpose in purposes)
            {
                var hasConsent = await _consentService.HasConsentAsync(userId, purpose);
                var status = hasConsent ? "✓ Granted" : "✗ Not granted";
                statusLines.Add($"{purpose}: {status}");
            }

            MessageBox.Show(
                $"Consent Status:\n\n{string.Join("\n", statusLines)}",
                "Privacy Consent Status",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load consent status");
            MessageBox.Show($"Failed to load consent status: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ── Phase 11: Analytics ───────────────────────────────────────────────

    private async Task LoadAnalyticsAsync()
    {
        if (_analytics == null)
        {
            MessageBox.Show(
                "Analytics service is not available. Make sure IMemoryAnalytics is registered.",
                "Analytics Unavailable",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        try
        {
            IsLoadingAnalytics = true;
            StatusMessage = "Loading analytics...";

            var stats = await _analytics.GetStatisticsAsync(CancellationToken.None);

            TotalMemories = stats.TotalCount;
            EncryptedMemories = stats.BySensitivity.TryGetValue("PrivacyCritical", out var criticalCount) ? criticalCount : 0;
            SemanticMemories = 0; // Not tracked in current stats structure
            MostCommonType = stats.ByType.OrderByDescending(x => x.Value).FirstOrDefault().Key ?? "N/A";

            StatusMessage = $"Analytics loaded: {TotalMemories} total memories";
            
            // Show summary
            var encryptedPct = stats.TotalCount > 0 ? (double)EncryptedMemories / stats.TotalCount * 100 : 0;
            
            var summary = $"Memory Statistics:\n\n" +
                         $"Total Memories: {stats.TotalCount:N0}\n" +
                         $"Confirmed: {stats.ConfirmedCount:N0} ({stats.ConfirmedPercentage:F1}%)\n" +
                         $"Privacy Critical: {EncryptedMemories:N0} ({encryptedPct:F1}%)\n" +
                         $"Most Common Type: {MostCommonType}\n" +
                         $"Average Confidence: {stats.AverageConfidence:F2}\n" +
                         $"Average Age: {stats.AverageAgeInDays:F1} days\n" +
                         $"Potential Duplicates: {stats.PotentialDuplicates:N0}\n" +
                         $"Memories/Day: {stats.MemoriesPerDay:F2}\n\n" +
                         $"By Type:\n";

            foreach (var kvp in stats.ByType.OrderByDescending(x => x.Value))
            {
                summary += $"  {kvp.Key}: {kvp.Value:N0}\n";
            }

            summary += $"\nBy Sensitivity:\n";
            foreach (var kvp in stats.BySensitivity.OrderByDescending(x => x.Value))
            {
                summary += $"  {kvp.Key}: {kvp.Value:N0}\n";
            }

            if (stats.OldestMemory.HasValue)
            {
                summary += $"\nOldest Memory: {stats.OldestMemory.Value:yyyy-MM-dd HH:mm}";
            }
            if (stats.NewestMemory.HasValue)
            {
                summary += $"\nNewest Memory: {stats.NewestMemory.Value:yyyy-MM-dd HH:mm}";
            }

            MessageBox.Show(summary, "Memory Analytics", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load analytics");
            StatusMessage = $"Analytics failed: {ex.Message}";
            MessageBox.Show($"Failed to load analytics: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoadingAnalytics = false;
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
