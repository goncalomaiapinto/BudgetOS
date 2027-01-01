using System.Text;
using Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Api.Import;

/// <summary>"ApplePay" section of the configuration.</summary>
public class ApplePayOptions
{
    /// <summary>The export written by the iPhone (iCloud Drive). Only ever read.</summary>
    public string File { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "iCloudDrive", "applepay.txt");

    /// <summary>Card name in the file → account name in the app. A card named like an account needs no entry.</summary>
    public Dictionary<string, string> Cards { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>"Category/Subcategory" for merchants never seen before; their description gets <see cref="ApplePayImporter.ReviewMarker"/>.</summary>
    public string FallbackSubCategory { get; set; } = "Serviços/Outros";

    /// <summary>An existing transaction up to this many days apart (same account, type, amount) is the same payment.</summary>
    public int ReconcileDays { get; set; } = 3;

    public bool ImportOnStartup { get; set; } = true;
}

public record InvalidLine(int Line, string Content, string Message);

/// <param name="Invalid">Every unreadable line in the file (also the ones already reported by earlier syncs).</param>
public record SyncResult(
    string File, bool FileFound, int Created, int Reconciled, int AlreadyImported, List<InvalidLine> Invalid, List<string> Warnings);

/// <summary>
/// Imports Apple Pay payments: new lines become transactions (or are reconciled with one that already exists), and every
/// processed line is recorded in <see cref="ImportedLine"/>, so importing the same file again changes nothing.
/// </summary>
public class ApplePayImporter(AppDbContext db, IOptions<ApplePayOptions> options, ILogger<ApplePayImporter> logger)
{
    public const string Source = "ApplePay";
    public const string HashPrefix = "applepay:";
    public const string ReviewMarker = "[rever] ";

    // The startup sync and the "Sincronizar" button must not run at the same time.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<SyncResult> SyncAsync(CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try { return await RunAsync(ct); }
        finally { Gate.Release(); }
    }

    private async Task<SyncResult> RunAsync(CancellationToken ct)
    {
        var o = options.Value;
        var warnings = new List<string>();
        if (!System.IO.File.Exists(o.File))
        {
            logger.LogInformation("Apple Pay: o ficheiro {File} ainda não existe; nada a importar.", o.File);
            return new SyncResult(o.File, false, 0, 0, 0, [], warnings);
        }

        List<string> text;
        try { text = await ReadLinesAsync(o.File, ct); }
        catch (IOException e)
        {
            // e.g. an iCloud file that hasn't been downloaded to this PC yet
            logger.LogWarning(e, "Apple Pay: não foi possível ler {File}.", o.File);
            warnings.Add($"Não foi possível ler o ficheiro: {e.Message}");
            return new SyncResult(o.File, true, 0, 0, 0, [], warnings);
        }

        var (lines, errors) = ApplePayParser.Parse(text);
        var known = (await db.ImportedLines.Where(l => l.Source == Source).Select(l => l.Hash).ToListAsync(ct)).ToHashSet();
        var accounts = await db.Accounts.AsNoTracking().ToListAsync(ct);
        var defaultAccount = accounts.FirstOrDefault(a => a.IsDefault) ?? accounts.OrderBy(a => a.SortOrder).First();
        var now = DateTime.UtcNow;
        var taken = new HashSet<int>();
        int created = 0, reconciled = 0, already = 0;

        foreach (var line in lines)
        {
            if (known.Contains(line.Hash)) { already++; continue; }

            var account = ResolveAccount(line.Card, accounts, o, defaultAccount, warnings);
            var type = line.Amount < 0 ? EntryType.Income : EntryType.Expense; // negative = refund
            var amount = Math.Abs(line.Amount);
            var date = DateOnly.FromDateTime(line.When);

            var match = await FindMatchAsync(account.Id, type, amount, date, o.ReconcileDays, taken, ct);
            var record = new ImportedLine
            {
                Hash = line.Hash, Source = Source, LineNumber = line.LineNumber, RawLine = Truncate(line.Raw, 1000), ProcessedAt = now,
            };
            if (match is { } id)
            {
                taken.Add(id);
                record.Status = ImportLineStatus.Reconciled;
                record.TransactionId = id;
                record.Message = $"Conciliada com a transação #{id} (mesmo valor, data até {o.ReconcileDays} dias).";
                reconciled++;
            }
            else
            {
                var (categoryId, subCategoryId, isKnown) = await CategorizeAsync(line.Merchant, type, o, ct);
                var transaction = new Transaction
                {
                    Date = date, Type = type, CategoryId = categoryId, SubCategoryId = subCategoryId, AccountId = account.Id, Amount = amount,
                    Description = Truncate((isKnown ? "" : ReviewMarker) + line.Merchant, 500),
                    Source = TransactionSource.Import, ImportHash = HashPrefix + line.Hash, CreatedAt = now, UpdatedAt = now,
                };
                db.Transactions.Add(transaction);
                record.Status = ImportLineStatus.Created;
                record.Transaction = transaction;
                created++;
            }
            db.ImportedLines.Add(record);
            known.Add(line.Hash);
        }

        foreach (var e in errors)
        {
            logger.LogWarning("Apple Pay: linha {Line} inválida ({Message}): {Raw}", e.LineNumber, e.Message, e.Raw);
            if (known.Add(e.Hash))
                db.ImportedLines.Add(new ImportedLine
                {
                    Hash = e.Hash, Source = Source, LineNumber = e.LineNumber, RawLine = Truncate(e.Raw, 1000),
                    Status = ImportLineStatus.Invalid, Message = Truncate(e.Message, 500), ProcessedAt = now,
                });
        }

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Apple Pay: {Created} criada(s), {Reconciled} conciliada(s), {Already} já importada(s), {Invalid} inválida(s).",
            created, reconciled, already, errors.Count);
        return new SyncResult(o.File, true, created, reconciled, already,
            errors.Select(e => new InvalidLine(e.LineNumber, e.Raw, e.Message)).ToList(), warnings);
    }

    /// <summary>Read-only, and without locking the file for iCloud or the iPhone's shortcut.</summary>
    private static async Task<List<string>> ReadLinesAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var lines = new List<string>();
        while (await reader.ReadLineAsync(ct) is { } l) lines.Add(l);
        return lines;
    }

    private Account ResolveAccount(string card, List<Account> accounts, ApplePayOptions o, Account fallback, List<string> warnings)
    {
        var name = o.Cards.TryGetValue(card, out var mapped) ? mapped : card;
        var account = accounts.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (account is not null) return account;
        var message = $"Cartão \"{card}\" sem conta associada (ApplePay:Cards): usada a conta {fallback.Name}.";
        if (!warnings.Contains(message))
        {
            warnings.Add(message);
            logger.LogWarning("Apple Pay: {Message}", message);
        }
        return fallback;
    }

    /// <summary>
    /// An existing transaction for the same payment: same account, type and amount, close date, not created by this import
    /// and not already reconciled with another line.
    /// </summary>
    private async Task<int?> FindMatchAsync(int accountId, EntryType type, decimal amount, DateOnly date, int days,
        IReadOnlySet<int> taken, CancellationToken ct)
    {
        var from = date.AddDays(-days);
        var to = date.AddDays(days);
        var candidates = await db.Transactions.AsNoTracking()
            .Where(t => t.AccountId == accountId && t.Type == type && t.Amount == amount && t.Date >= from && t.Date <= to)
            .Where(t => t.ImportHash == null || !t.ImportHash.StartsWith(HashPrefix))
            .Where(t => !db.ImportedLines.Any(l => l.TransactionId == t.Id && l.Status == ImportLineStatus.Reconciled))
            .Select(t => new ReconcileCandidate(t.Id, t.Date))
            .ToListAsync(ct);
        return Reconciler.Pick(date, candidates, days, taken);
    }

    private readonly Dictionary<(string, EntryType), (int, int?, bool)> categoryCache = [];

    /// <summary>
    /// The category you used most for this merchant (same description, case-insensitive). Refunds without history go to
    /// Receitas › Reembolsos; new merchants to the configured fallback, flagged for review.
    /// </summary>
    private async Task<(int CategoryId, int? SubCategoryId, bool Known)> CategorizeAsync(string merchant, EntryType type, ApplePayOptions o, CancellationToken ct)
    {
        if (categoryCache.TryGetValue((merchant.ToUpperInvariant(), type), out var cached)) return cached;
        var usual = await db.Transactions.AsNoTracking()
            .Where(t => t.Type == type && t.Description == merchant)
            .GroupBy(t => new { t.CategoryId, t.SubCategoryId })
            .OrderByDescending(g => g.Count())
            .Select(g => new { g.Key.CategoryId, g.Key.SubCategoryId })
            .FirstOrDefaultAsync(ct);
        (int, int?, bool) result;
        if (usual is not null) result = (usual.CategoryId, usual.SubCategoryId, true);
        else
        {
            var (cat, sub) = type == EntryType.Income ? ("Receitas", "Reembolsos") : SplitPath(o.FallbackSubCategory);
            var s = await db.SubCategories.AsNoTracking()
                .Where(x => x.Category.Type == type && x.Category.Name == cat && x.Name == sub)
                .Select(x => new { x.CategoryId, x.Id })
                .FirstOrDefaultAsync(ct);
            if (s is not null) result = (s.CategoryId, s.Id, type == EntryType.Income);
            else
            {
                // The configured category doesn't exist (renamed?): any category of the right type, flagged for review.
                var any = await db.Categories.AsNoTracking().Where(c => c.Type == type).OrderBy(c => c.SortOrder).Select(c => c.Id).FirstAsync(ct);
                result = (any, null, false);
            }
        }
        categoryCache[(merchant.ToUpperInvariant(), type)] = result;
        return result;
    }

    private static (string, string) SplitPath(string path)
    {
        var parts = path.Split('/', 2, StringSplitOptions.TrimEntries);
        return parts.Length == 2 ? (parts[0], parts[1]) : (parts[0], "Outros");
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>Imports once when the app starts (after the migrations), without holding up the start.</summary>
public class ApplePayStartupSync(IServiceProvider services, ILogger<ApplePayStartupSync> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ApplePayImporter>().SyncAsync(stoppingToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Apple Pay: a importação no arranque falhou.");
        }
    }
}
