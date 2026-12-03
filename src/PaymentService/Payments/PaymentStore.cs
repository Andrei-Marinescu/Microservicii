namespace PaymentService.Payments;

public enum PaymentState
{
    Pending,
    Succeeded,
}

public sealed record PaymentRecord(
    Guid OrderId,
    string PaymentId,
    string Provider,
    long AmountCents,
    string Currency,
    PaymentState State,
    string? CorrelationId,
    DateTimeOffset UpdatedAt);

/// <summary>Evidența plăților (în memorie), cheia fiind identificatorul comenzii.</summary>
public sealed class PaymentStore
{
    private readonly Dictionary<Guid, PaymentRecord> _payments = new();
    private readonly object _lock = new();

    public PaymentRecord? Find(Guid orderId)
    {
        lock (_lock)
        {
            return _payments.GetValueOrDefault(orderId);
        }
    }

    public PaymentRecord? FindByPaymentId(string paymentId)
    {
        lock (_lock)
        {
            return _payments.Values.FirstOrDefault(p => p.PaymentId == paymentId);
        }
    }

    public void Upsert(PaymentRecord record)
    {
        lock (_lock)
        {
            if (_payments.TryGetValue(record.OrderId, out var existing) && existing.State == PaymentState.Succeeded)
            {
                return;
            }

            _payments[record.OrderId] = record;
        }
    }

    /// <summary>
    /// Trece plata în starea „Succeeded”. Întoarce false dacă plata era deja confirmată,
    /// astfel încât PaymentCompleted să fie publicat o singură dată (de exemplu, din răspunsul Stripe și din webhook).
    /// </summary>
    public bool TryMarkSucceeded(Guid orderId, string paymentId, string provider, long amountCents, string currency,
        string? correlationId)
    {
        lock (_lock)
        {
            if (_payments.TryGetValue(orderId, out var existing) && existing.State == PaymentState.Succeeded)
            {
                return false;
            }

            _payments[orderId] = new PaymentRecord(orderId, paymentId, provider, amountCents, currency,
                PaymentState.Succeeded, correlationId ?? existing?.CorrelationId, DateTimeOffset.UtcNow);
            return true;
        }
    }
}
