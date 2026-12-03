using FinanceLogistics.Application.Imports;

namespace FinanceLogistics.Infrastructure.Imports;

// Legacy PO-only confirmation cannot bypass the trusted review and publication transaction.
// Other Finance/Logistics sources have their own confirmation stores and are unchanged.
public sealed class SqlPoConfirmationStore : IPoConfirmationStore
{
    public Task<ConfirmPoResult> ConfirmAtomicallyAsync(ConfirmPoCommand command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        throw new PoImportFault(409,"PO_RELEASE_REVIEW_REQUIRED","Use the controlled Finance release review.");
    }
}
