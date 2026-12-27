using System.Runtime.CompilerServices;

// Allow the test project to access internal implementation types
// (SqliteConversationHistory, SqliteEntityMemory, ConversationContextBuilder).
[assembly: InternalsVisibleTo("JARVIS.MemoryAndKnowledge.Tests")]
