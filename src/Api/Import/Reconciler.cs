namespace Api.Import;

public record ReconcileCandidate(int Id, DateOnly Date);

/// <summary>
/// Decides which existing transaction an imported movement is "the same as": same account, type and amount were already
/// filtered by the caller; here the closest date within the window wins (ties: the oldest transaction), skipping the ones
/// already taken by another line. Used by the Apple Pay import; a bank statement import would use it the other way round.
/// </summary>
public static class Reconciler
{
    public static int? Pick(DateOnly date, IEnumerable<ReconcileCandidate> candidates, int days, IReadOnlySet<int> taken) =>
        candidates
            .Where(c => !taken.Contains(c.Id) && Math.Abs(c.Date.DayNumber - date.DayNumber) <= days)
            .OrderBy(c => Math.Abs(c.Date.DayNumber - date.DayNumber))
            .ThenBy(c => c.Id)
            .Select(c => (int?)c.Id)
            .FirstOrDefault();
}
