using System.Collections.Concurrent;

namespace Shop.Shared.Messaging;

/// <summary>
/// Reține identificatorii mesajelor deja procesate, pentru ca un destinatar să fie idempotent:
/// un mesaj livrat de mai multe ori (livrare „cel puțin o dată”) produce efectul o singură dată.
/// </summary>
public interface IProcessedMessageStore
{
    Task<bool> IsProcessedAsync(string consumer, string messageId, CancellationToken cancellationToken);

    Task MarkProcessedAsync(string consumer, string messageId, CancellationToken cancellationToken);
}

/// <summary>Implementare în memorie, suficientă pentru serviciile fără bază de date proprie.</summary>
public sealed class InMemoryProcessedMessageStore : IProcessedMessageStore
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _processed = new();

    public Task<bool> IsProcessedAsync(string consumer, string messageId, CancellationToken cancellationToken) =>
        Task.FromResult(_processed.ContainsKey(Key(consumer, messageId)));

    public Task MarkProcessedAsync(string consumer, string messageId, CancellationToken cancellationToken)
    {
        _processed.TryAdd(Key(consumer, messageId), DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }

    private static string Key(string consumer, string messageId) => $"{consumer}:{messageId}";
}
