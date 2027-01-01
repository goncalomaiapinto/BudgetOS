using System.Security.Cryptography;
using Api.Data;
using Api.Import;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Api.Tests;

/// <summary>
/// Runs the importer against a throwaway LocalDB database (created, migrated and seeded for each test, then dropped)
/// and a temporary file with made-up payments. Never touches the real database or iCloud Drive.
/// </summary>
public class ApplePayImporterTests : IAsyncLifetime
{
    private readonly string dbName = $"OrcamentoPessoal_Tests_{Guid.NewGuid():N}";
    private readonly string file = Path.Combine(Path.GetTempPath(), $"applepay-test-{Guid.NewGuid():N}.txt");
    private AppDbContext db = null!;
    private int bank;

    public async Task InitializeAsync()
    {
        db = NewContext();
        await db.Database.MigrateAsync();
        await Seed.RunAsync(db);
        var account = new Account { Name = "Banco Teste", Kind = AccountKind.Bank, SortOrder = 5 };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        bank = account.Id;
    }

    public async Task DisposeAsync()
    {
        await db.Database.EnsureDeletedAsync();
        await db.DisposeAsync();
        File.Delete(file);
    }

    private AppDbContext NewContext() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer($@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True").Options);

    private async Task<SyncResult> Sync()
    {
        // A fresh context per sync, like a new request.
        await using var ctx = NewContext();
        var options = new ApplePayOptions { File = file, Cards = new(StringComparer.OrdinalIgnoreCase) { ["Cartão Teste"] = "Banco Teste" } };
        return await new ApplePayImporter(ctx, Options.Create(options), NullLogger<ApplePayImporter>.Instance).SyncAsync();
    }

    private async Task<int> AddExisting(string description, decimal amount, DateOnly date, string category, string sub)
    {
        var s = await db.SubCategories.Include(x => x.Category).FirstAsync(x => x.Category.Name == category && x.Name == sub);
        var t = new Transaction
        {
            Date = date, Type = s.Category.Type, CategoryId = s.CategoryId, SubCategoryId = s.Id, AccountId = bank,
            Amount = amount, Description = description, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        db.Transactions.Add(t);
        await db.SaveChangesAsync();
        return t.Id;
    }

    [Fact]
    public async Task Importing_twice_creates_once_keeps_invalid_lines_visible_and_never_touches_the_file()
    {
        await File.WriteAllLinesAsync(file, [
            "data;comerciante;valor;cartão",
            "2027-01-05 13:45:10;Padaria Exemplo;2,35 €;Cartão Teste",
            "2027-01-05 13:45:10;Padaria Exemplo;2,35 €;Cartão Teste",
            "2027-01-06 20:10:00;Loja Teste;15,00;Cartão Teste",
            "2027-01-07 11:00:00;Loja Estrangeira;$9.99;Cartão Teste",
        ]);
        var before = (Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(file))), File.GetLastWriteTimeUtc(file));

        var first = await Sync();
        var second = await Sync();

        Assert.Equal((3, 0, 0), (first.Created, first.Reconciled, first.AlreadyImported));
        Assert.Equal((0, 0, 3), (second.Created, second.Reconciled, second.AlreadyImported));
        Assert.All(new[] { first, second }, r => Assert.Contains("Moeda não suportada", Assert.Single(r.Invalid).Message));
        Assert.Equal(3, await db.Transactions.CountAsync(t => t.ImportHash!.StartsWith(ApplePayImporter.HashPrefix)));
        Assert.Equal(4, await db.ImportedLines.CountAsync());
        Assert.Equal(before, (Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(file))), File.GetLastWriteTimeUtc(file)));
    }

    [Fact]
    public async Task The_same_payment_on_consecutive_days_synced_separately_gives_two_transactions()
    {
        // An Apple Pay transaction is never a reconciliation candidate for another Apple Pay line.
        await File.WriteAllLinesAsync(file, ["2027-01-05 08:10:00;Café Teste;1,20 €;Cartão Teste"]);
        var first = await Sync();
        await File.AppendAllLinesAsync(file, ["2027-01-06 08:10:00;Café Teste;1,20 €;Cartão Teste"]);
        var second = await Sync();

        Assert.Equal((1, 0, 0), (first.Created, first.Reconciled, first.AlreadyImported));
        Assert.Equal((1, 0, 1), (second.Created, second.Reconciled, second.AlreadyImported));
        var dates = await db.Transactions.Where(t => t.Amount == 1.20m).OrderBy(t => t.Date).Select(t => t.Date).ToListAsync();
        Assert.Equal([new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 6)], dates);
        Assert.Equal(0, await db.ImportedLines.CountAsync(l => l.Status == ImportLineStatus.Reconciled));
    }

    [Fact]
    public async Task A_payment_already_in_the_app_is_reconciled_once()
    {
        var existing = await AddExisting("Compra no banco", 12.50m, new DateOnly(2027, 1, 2), "Dia a Dia", "Restaurante");
        await File.WriteAllLinesAsync(file, [
            "2027-01-03 12:00:00;Restaurante Teste;12,50;Cartão Teste", // same payment, a day later
            "2027-01-04 12:00:00;Restaurante Teste;12,50;Cartão Teste", // another one: the existing transaction is taken
        ]);

        var result = await Sync();

        Assert.Equal((1, 1), (result.Created, result.Reconciled));
        var line = await db.ImportedLines.SingleAsync(l => l.Status == ImportLineStatus.Reconciled);
        Assert.Equal(existing, line.TransactionId);
        Assert.Equal(2, await db.Transactions.CountAsync(t => t.Amount == 12.50m));
    }

    [Fact]
    public async Task Reuses_the_category_you_chose_before_and_flags_new_merchants_for_review()
    {
        await AddExisting("Supermercado Teste", 30m, new DateOnly(2026, 12, 1), "Dia a Dia", "Supermercado");
        await File.WriteAllLinesAsync(file, [
            "2027-01-05 10:00:00;Supermercado Teste;8,40;Cartão Teste",
            "2027-01-05 11:00:00;Loja Nunca Vista;5,00;Cartão Teste",
        ]);

        await Sync();

        var known = await db.Transactions.Include(t => t.SubCategory).SingleAsync(t => t.Amount == 8.40m);
        var unknown = await db.Transactions.Include(t => t.SubCategory).ThenInclude(s => s!.Category).SingleAsync(t => t.Amount == 5m);
        Assert.Equal(("Supermercado Teste", "Supermercado"), (known.Description, known.SubCategory!.Name));
        Assert.Equal($"{ApplePayImporter.ReviewMarker}Loja Nunca Vista", unknown.Description);
        Assert.Equal(("Serviços", "Outros"), (unknown.SubCategory!.Category.Name, unknown.SubCategory.Name));
    }

    [Fact]
    public async Task A_refund_is_income_in_reembolsos()
    {
        await File.WriteAllLinesAsync(file, ["2027-01-08 09:30:00;Loja Teste;-19,99 €;Cartão Teste"]);

        await Sync();

        var t = await db.Transactions.Include(x => x.SubCategory).ThenInclude(s => s!.Category).SingleAsync(x => x.Amount == 19.99m);
        Assert.Equal((EntryType.Income, "Receitas", "Reembolsos", bank), (t.Type, t.SubCategory!.Category.Name, t.SubCategory.Name, t.AccountId));
    }

    [Fact]
    public async Task An_unknown_card_goes_to_the_main_account_with_a_warning()
    {
        await File.WriteAllLinesAsync(file, ["2027-01-08 09:30:00;Loja Teste;4,00;Cartão Misterioso"]);

        var result = await Sync();

        Assert.Contains("Cartão Misterioso", Assert.Single(result.Warnings));
        var main = await db.Accounts.SingleAsync(a => a.IsDefault);
        Assert.Equal(main.Id, (await db.Transactions.SingleAsync(t => t.Amount == 4m)).AccountId);
    }

    [Fact]
    public async Task A_missing_file_is_not_an_error()
    {
        var result = await Sync();

        Assert.False(result.FileFound);
        Assert.Equal(0, result.Created);
        Assert.False(File.Exists(file));
    }
}
