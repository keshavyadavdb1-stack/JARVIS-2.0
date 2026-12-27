using System;
using System.Linq;
using System.Threading.Tasks;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.MemoryAndKnowledge.Tests;

public class Phase7_2_ConversationThreadingTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-phase72-{Guid.NewGuid():N}.db");
    private JarvisDatabase _db = null!;
    private ConversationThreadManager _threadManager = null!;
    private TurnRelationshipTracker _relationshipTracker = null!;
    private SessionGrouper _sessionGrouper = null!;

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();

        _threadManager = new ConversationThreadManager(_db, NullLogger<ConversationThreadManager>.Instance);
        _relationshipTracker = new TurnRelationshipTracker(_db, NullLogger<TurnRelationshipTracker>.Instance);
        _sessionGrouper = new SessionGrouper(_db, NullLogger<SessionGrouper>.Instance);
    }

    public Task DisposeAsync()
    {
        _db.Dispose();
        try { File.Delete(_dbPath); } catch { /* ignore */ }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task CreateRootThread_ShouldCreateNewThread()
    {
        // Arrange
        var sessionId = Guid.NewGuid().ToString();
        var topic = "Weather discussion";

        // Act
        var thread = await _threadManager.CreateRootThreadAsync(sessionId, topic);

        // Assert
        Assert.NotNull(thread);
        Assert.NotNull(thread.ThreadId);
        Assert.Null(thread.ParentThreadId);
        Assert.Equal(thread.ThreadId, thread.RootThreadId);
        Assert.Equal(topic, thread.Topic);
    }

    [Fact]
    public async Task BranchThread_ShouldCreateChildThread()
    {
        // Arrange
        var sessionId = Guid.NewGuid().ToString();
        var parentThread = await _threadManager.CreateRootThreadAsync(sessionId, "Main topic");
        var branchPointTurnId = Guid.NewGuid().ToString();
        var branchTopic = "Side question";

        // Act
        var childThread = await _threadManager.BranchThreadAsync(parentThread.ThreadId, branchPointTurnId, sessionId, branchTopic);

        // Assert
        Assert.NotNull(childThread);
        Assert.NotEqual(parentThread.ThreadId, childThread.ThreadId);
        Assert.Equal(parentThread.ThreadId, childThread.ParentThreadId);
        Assert.Equal(parentThread.RootThreadId, childThread.RootThreadId);
        Assert.Equal(branchPointTurnId, childThread.BranchPointTurnId);
        Assert.Equal(branchTopic, childThread.Topic);
    }

    [Fact]
    public async Task GetThreadHierarchy_ShouldIncludeChildren()
    {
        // Arrange
        var sessionId = Guid.NewGuid().ToString();
        var root = await _threadManager.CreateRootThreadAsync(sessionId, "Root");
        var child1 = await _threadManager.BranchThreadAsync(root.ThreadId, Guid.NewGuid().ToString(), sessionId, "Child 1");
        var child2 = await _threadManager.BranchThreadAsync(root.ThreadId, Guid.NewGuid().ToString(), sessionId, "Child 2");
        var grandchild = await _threadManager.BranchThreadAsync(child1.ThreadId, Guid.NewGuid().ToString(), sessionId, "Grandchild");

        // Act - Get ancestor chain from grandchild
        var hierarchy = await _threadManager.GetThreadHierarchyAsync(grandchild.ThreadId);

        // Assert - Should return path from grandchild to root
        Assert.Equal(3, hierarchy.Count); // grandchild -> child1 -> root
        Assert.Equal(grandchild.ThreadId, hierarchy[0].ThreadId);
        Assert.Equal(child1.ThreadId, hierarchy[1].ThreadId);
        Assert.Equal(root.ThreadId, hierarchy[2].ThreadId);
    }

    [Fact]
    public async Task GetChildThreads_ShouldReturnDirectChildren()
    {
        // Arrange
        var sessionId = Guid.NewGuid().ToString();
        var root = await _threadManager.CreateRootThreadAsync(sessionId, "Root");
        var child1 = await _threadManager.BranchThreadAsync(root.ThreadId, Guid.NewGuid().ToString(), sessionId, "Child 1");
        var child2 = await _threadManager.BranchThreadAsync(root.ThreadId, Guid.NewGuid().ToString(), sessionId, "Child 2");
        var grandchild = await _threadManager.BranchThreadAsync(child1.ThreadId, Guid.NewGuid().ToString(), sessionId, "Grandchild");

        // Act
        var children = await _threadManager.GetChildThreadsAsync(root.ThreadId);

        // Assert
        Assert.Equal(2, children.Count);
        Assert.Contains(children, c => c.ThreadId == child1.ThreadId);
        Assert.Contains(children, c => c.ThreadId == child2.ThreadId);
        Assert.DoesNotContain(children, c => c.ThreadId == grandchild.ThreadId); // Should not include grandchildren
    }

    [Fact]
    public async Task RecordTurnRelationship_ShouldCreateLink()
    {
        // Arrange
        var sourceTurnId = Guid.NewGuid().ToString();
        var targetTurnId = Guid.NewGuid().ToString();
        var relationshipType = TurnRelationshipType.FollowUp;
        var confidence = 0.95;

        // Act
        var relationshipId = await _relationshipTracker.RecordRelationshipAsync(
            sourceTurnId, targetTurnId, relationshipType, confidence);

        // Assert
        Assert.NotNull(relationshipId);

        var outgoing = await _relationshipTracker.GetOutgoingRelationshipsAsync(sourceTurnId);
        Assert.Single(outgoing);
        Assert.Equal(targetTurnId, outgoing[0].TargetTurnId);
        Assert.Equal(relationshipType, outgoing[0].RelationshipType);
        Assert.Equal(confidence, outgoing[0].Confidence);
    }

    [Fact]
    public async Task GetIncomingRelationships_ShouldReturnCorrectLinks()
    {
        // Arrange
        var turn1 = Guid.NewGuid().ToString();
        var turn2 = Guid.NewGuid().ToString();
        var turn3 = Guid.NewGuid().ToString();

        await _relationshipTracker.RecordRelationshipAsync(turn1, turn2, TurnRelationshipType.FollowUp, 0.9);
        await _relationshipTracker.RecordRelationshipAsync(turn3, turn2, TurnRelationshipType.Clarification, 0.85);

        // Act
        var incoming = await _relationshipTracker.GetIncomingRelationshipsAsync(turn2);

        // Assert
        Assert.Equal(2, incoming.Count);
        Assert.Contains(incoming, r => r.SourceTurnId == turn1 && r.RelationshipType == TurnRelationshipType.FollowUp);
        Assert.Contains(incoming, r => r.SourceTurnId == turn3 && r.RelationshipType == TurnRelationshipType.Clarification);
    }

    [Fact]
    public async Task GetConversationChain_ShouldBuildCompleteChain()
    {
        // Arrange
        var turn1 = Guid.NewGuid().ToString();
        var turn2 = Guid.NewGuid().ToString();
        var turn3 = Guid.NewGuid().ToString();
        var turn4 = Guid.NewGuid().ToString();

        // Build chain: turn1 -> turn2 -> turn3, turn4 (separate)
        await _relationshipTracker.RecordRelationshipAsync(turn1, turn2, TurnRelationshipType.FollowUp, 0.9);
        await _relationshipTracker.RecordRelationshipAsync(turn2, turn3, TurnRelationshipType.Continuation, 0.95);

        // Act
        var chain = await _relationshipTracker.GetConversationChainAsync(turn3, maxDepth: 10);

        // Assert - Chain is returned in reverse chronological order (most recent first)
        Assert.Equal(3, chain.Count);
        Assert.Equal(turn3, chain[0]); // Most recent (start)
        Assert.Equal(turn2, chain[1]);
        Assert.Equal(turn1, chain[2]); // Oldest
    }

    [Fact]
    public async Task CreateSessionGroup_ShouldCreateNewGroup()
    {
        // Arrange
        var groupName = "Weather conversations";
        var topicSignature = "weather forecast temperature";

        // Act
        var group = await _sessionGrouper.CreateGroupAsync(groupName, topicSignature);

        // Assert
        Assert.NotNull(group);
        Assert.NotNull(group.GroupId);
        Assert.Equal(groupName, group.GroupName);
        Assert.Equal(topicSignature, group.TopicSignature);
    }

    [Fact]
    public async Task AddSessionToGroup_ShouldLinkSessionAndGroup()
    {
        // Arrange
        var group = await _sessionGrouper.CreateGroupAsync("Test Group", "test topic");
        var sessionId = Guid.NewGuid().ToString();
        var similarityScore = 0.87;

        // Act
        await _sessionGrouper.AddSessionToGroupAsync(group.GroupId, sessionId, similarityScore);

        // Assert
        var members = await _sessionGrouper.GetGroupMembersAsync(group.GroupId);
        Assert.Single(members);
        Assert.Equal(sessionId, members[0].SessionId);
        Assert.Equal(similarityScore, members[0].SimilarityScore);
    }

    [Fact]
    public async Task GetGroupMembers_ShouldReturnAllSessions()
    {
        // Arrange
        var group = await _sessionGrouper.CreateGroupAsync("Multi-session group", "shared topic");
        var session1 = Guid.NewGuid().ToString();
        var session2 = Guid.NewGuid().ToString();
        var session3 = Guid.NewGuid().ToString();

        await _sessionGrouper.AddSessionToGroupAsync(group.GroupId, session1, 0.9);
        await _sessionGrouper.AddSessionToGroupAsync(group.GroupId, session2, 0.85);
        await _sessionGrouper.AddSessionToGroupAsync(group.GroupId, session3, 0.78);

        // Act
        var members = await _sessionGrouper.GetGroupMembersAsync(group.GroupId);

        // Assert
        Assert.Equal(3, members.Count);
        Assert.Contains(members, m => m.SessionId == session1 && m.SimilarityScore == 0.9);
        Assert.Contains(members, m => m.SessionId == session2 && m.SimilarityScore == 0.85);
        Assert.Contains(members, m => m.SessionId == session3 && m.SimilarityScore == 0.78);
    }

    [Fact]
    public async Task IntegrationScenario_CompleteThreadingWorkflow()
    {
        // This test demonstrates a complete conversation threading scenario

        // 1. Create initial conversation thread
        var sessionId = Guid.NewGuid().ToString();
        var rootThread = await _threadManager.CreateRootThreadAsync(sessionId, "Planning a trip");

        // 2. Record conversation turns
        var turn1Id = Guid.NewGuid().ToString(); // "I want to plan a trip"
        var turn2Id = Guid.NewGuid().ToString(); // "Where would you like to go?"
        var turn3Id = Guid.NewGuid().ToString(); // "Maybe Paris or Rome"
        var turn4Id = Guid.NewGuid().ToString(); // "What's the weather like in Paris?"

        // 3. Link turns with relationships
        await _relationshipTracker.RecordRelationshipAsync(turn1Id, turn2Id, TurnRelationshipType.FollowUp, 0.95);
        await _relationshipTracker.RecordRelationshipAsync(turn2Id, turn3Id, TurnRelationshipType.FollowUp, 0.9);
        await _relationshipTracker.RecordRelationshipAsync(turn3Id, turn4Id, TurnRelationshipType.FollowUp, 0.85);

        // 4. Branch thread for weather side-topic
        var weatherThread = await _threadManager.BranchThreadAsync(
            rootThread.ThreadId, turn4Id, sessionId, "Paris weather inquiry");

        // 5. Continue weather conversation
        var turn5Id = Guid.NewGuid().ToString(); // "Paris is mild in spring"
        var turn6Id = Guid.NewGuid().ToString(); // "What about Rome?"
        await _relationshipTracker.RecordRelationshipAsync(turn4Id, turn5Id, TurnRelationshipType.FollowUp, 0.9);
        await _relationshipTracker.RecordRelationshipAsync(turn5Id, turn6Id, TurnRelationshipType.Reference, 0.8);

        // 6. Create session group for travel conversations
        var travelGroup = await _sessionGrouper.CreateGroupAsync(
            "Travel Planning", "travel trip vacation destination weather");
        await _sessionGrouper.AddSessionToGroupAsync(travelGroup.GroupId, sessionId, 0.92);

        // Verify thread structure - check children of root
        var rootChildren = await _threadManager.GetChildThreadsAsync(rootThread.ThreadId);
        Assert.Single(rootChildren);
        Assert.Equal(weatherThread.ThreadId, rootChildren[0].ThreadId);

        // Verify conversation chain
        var chain = await _relationshipTracker.GetConversationChainAsync(turn6Id, maxDepth: 10);
        Assert.True(chain.Count >= 3); // Should include multiple related turns

        // Verify session grouping
        var groupMembers = await _sessionGrouper.GetGroupMembersAsync(travelGroup.GroupId);
        Assert.Single(groupMembers);
        Assert.Equal(sessionId, groupMembers[0].SessionId);
    }
}
