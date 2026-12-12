namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// The requests an automatic operation may make are spent: this one was not sent.
/// </summary>
public sealed class RequestBudgetException() : InvalidOperationException("The requests of this operation are spent.");
