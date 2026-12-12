namespace Gallery.Core.Models;

public sealed record LibraryJobStatus(bool IsRunning, string Workflow, string Message, int SuggestionCount, bool CanStop);
