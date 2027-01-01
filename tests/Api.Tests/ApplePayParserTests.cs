using Api.Import;

namespace Api.Tests;

public class ApplePayParserTests
{
    [Theory]
    [InlineData("12,50", 12.50)]
    [InlineData("12,5", 12.50)]
    [InlineData("€12,50", 12.50)]
    [InlineData("12,50 €", 12.50)]
    [InlineData("12,50 €", 12.50)]
    [InlineData("EUR 7.5", 7.50)]
    [InlineData("1.234,56 €", 1234.56)]
    [InlineData("1,234.56", 1234.56)]
    [InlineData("1.234", 1234)]
    [InlineData("3", 3)]
    [InlineData("-3,20 €", -3.20)]
    [InlineData("−3,20", -3.20)]
    public void Reads_amounts_with_symbol_and_decimal_comma(string text, decimal expected)
    {
        Assert.Null(ApplePayParser.ParseAmount(text, out var amount));
        Assert.Equal(expected, amount);
    }

    [Theory]
    [InlineData("$12.50")]
    [InlineData("12,50 USD")]
    [InlineData("£4")]
    [InlineData("฿120")]
    public void Other_currencies_are_invalid(string text)
    {
        Assert.Contains("Moeda não suportada", ApplePayParser.ParseAmount(text, out _));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("0,00")]
    [InlineData("12,50,1x")]
    public void Bad_amounts_are_invalid(string text)
    {
        Assert.NotNull(ApplePayParser.ParseAmount(text, out _));
    }

    [Fact]
    public void Parses_lines_and_reports_bad_ones_without_stopping()
    {
        var (lines, errors) = ApplePayParser.Parse([
            "﻿data;comerciante;valor;cartão",
            "2027-01-05 13:45:10;Padaria Exemplo;2,35 €;Cartão A",
            "",
            "05/01/2027 14:00;Loja;3,00;Cartão A",
            "2027-01-05 15:00:00;Sem valor;Cartão A",
            "2027-01-06 09:00:00;Loja Teste;$4.00;Cartão A",
            "2027-01-06 10:00:00;Café; Bar;1,10;Cartão B",
        ]);

        Assert.Equal(2, lines.Count);
        Assert.Equal(new DateTime(2027, 1, 5, 13, 45, 10), lines[0].When);
        Assert.Equal(("Padaria Exemplo", 2.35m, "Cartão A", 2), (lines[0].Merchant, lines[0].Amount, lines[0].Card, lines[0].LineNumber));
        Assert.Equal("Café; Bar", lines[1].Merchant); // a ';' inside the merchant name

        Assert.Equal([4, 5, 6], errors.Select(e => e.LineNumber));
        Assert.Contains("Data inválida", errors[0].Message);
        Assert.Contains("4 campos", errors[1].Message);
        Assert.Contains("Moeda não suportada", errors[2].Message);
    }

    [Fact]
    public void Identical_payments_get_different_hashes_that_stay_the_same_on_every_read()
    {
        string[] file = ["2027-01-05 08:00:00;Café Teste;0,80;Cartão A", "2027-01-05 08:00:00;Café Teste;0,80;Cartão A"];
        var first = ApplePayParser.Parse(file).Lines;
        var again = ApplePayParser.Parse(file).Lines;

        Assert.NotEqual(first[0].Hash, first[1].Hash);
        Assert.Equal(first.Select(l => l.Hash), again.Select(l => l.Hash));
    }
}

public class ReconcilerTests
{
    private static readonly DateOnly Day = new(2027, 1, 10);

    [Fact]
    public void Closest_date_wins_then_the_oldest_transaction()
    {
        ReconcileCandidate[] c = [new(5, Day.AddDays(2)), new(7, Day.AddDays(-1)), new(3, Day.AddDays(1))];
        Assert.Equal(3, Reconciler.Pick(Day, c, 3, new HashSet<int>()));
    }

    [Fact]
    public void Ignores_dates_outside_the_window_and_transactions_already_taken()
    {
        ReconcileCandidate[] c = [new(1, Day.AddDays(4)), new(2, Day)];
        Assert.Null(Reconciler.Pick(Day, c, 3, new HashSet<int> { 2 }));
    }
}
