using System.Globalization;
using System.Numerics;
using FinanceLogistics.Domain.Imports;

namespace FinanceLogistics.Infrastructure.Imports.Handoff;

public sealed record PoLineAmountControl(string? Sum, int Present, int Missing, int Negative);
public sealed record PoCurrencyControl(string? PoCurrency, int Rows, PoLineAmountControl InvoiceAmount,
    PoLineAmountControl PurchaseFunctionalAmount, PoLineAmountControl InvoiceFunctionalAmount);
public sealed record PoSiteControl(string SiteCode, int Rows, DateOnly? FirstTransactionDate, DateOnly? LastTransactionDate, int MissingReceiptNumber, int MissingInvoiceNumber,
    int DistinctReceiptNumberTexts, int DistinctInvoiceNumberTexts, IReadOnlyList<PoCurrencyControl> Currencies);
public static class PoReviewControls
{
    public const string Method = "PO-RAW-LINE-CONTROLS-V1";
    // Diagnostic arithmetic over persisted lines, NOT invoice deduplication, currency conversion,
    // ERP completeness proof, tax totals or business sign-off. Group by exact PO currency text.
    // BigInteger fixed scale avoids decimal accumulation overflow or silent precision loss.
    public static PoLineAmountControl Amounts(IEnumerable<decimal?> values)
    {
        BigInteger sum=0; int present=0, missing=0, negative=0;
        foreach (var value in values)
        {
            if (value is not decimal d) { missing++; continue; }
            present++; if (d<0) negative++;
            var bits=decimal.GetBits(d);
            BigInteger coefficient=(BigInteger)(uint)bits[0]+((BigInteger)(uint)bits[1]<<32)+((BigInteger)(uint)bits[2]<<64);
            coefficient*=BigInteger.Pow(10,28-((bits[3]>>16)&255));
            sum+=(bits[3]&int.MinValue)!=0 ? -coefficient : coefficient;
        }
        if (present==0) return new(null,present,missing,negative);
        var digits=BigInteger.Abs(sum).ToString(CultureInfo.InvariantCulture).PadLeft(29,'0');
        var fraction=digits[^28..].TrimEnd('0');
        var text=(sum.Sign<0?"-":"")+digits[..^28]+(fraction.Length==0?"":"."+fraction);
        return new(text,present,missing,negative);
    }
    public static IReadOnlyList<PoSiteControl> Build(IReadOnlyList<PoUpdateLine> rows)
    {
        if (rows.Any(x=>!string.Equals(x.SourceCodeText,"AGBS",StringComparison.OrdinalIgnoreCase)&&!string.Equals(x.SourceCodeText,"CSS",StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Unclassified PO row.");
        return new[]{"1000","6000"}.Select(site=>{
            var part=rows.Where(x=>string.Equals(x.SourceCodeText,site=="1000"?"AGBS":"CSS",StringComparison.OrdinalIgnoreCase)).ToArray();
            var groups=part.GroupBy(x=>x.PoCurrency,StringComparer.Ordinal).OrderBy(x=>x.Key,StringComparer.Ordinal)
                .Select(g=>new PoCurrencyControl(g.Key,g.Count(),Amounts(g.Select(x=>x.InvoiceAmount)),
                    Amounts(g.Select(x=>x.PurchaseFunctionalAmount)),Amounts(g.Select(x=>x.InvoiceFunctionalAmount)))).ToArray();
            return new PoSiteControl(site,part.Length,part.Select(x=>x.TransactionDate).Min(),part.Select(x=>x.TransactionDate).Max(),part.Count(x=>string.IsNullOrWhiteSpace(x.ReceiptNumber)),part.Count(x=>string.IsNullOrWhiteSpace(x.InvoiceNumber)),
                part.Select(x=>x.ReceiptNumber).Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).Count(),
                part.Select(x=>x.InvoiceNumber).Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).Count(),groups);
        }).ToArray();
    }
}
