using FinanceLogistics.Application.Imports;
namespace FinanceLogistics.Infrastructure.FinanceSources;
public enum FinanceFieldKind { Text, Identifier, Currency, Number, Date, Boolean }
public sealed record FinanceField(string Property, string Header, int Column, FinanceFieldKind Kind, int MaxLength, bool Required, int HeaderColumn);
public sealed record FinanceSourceProfile(string SourceCode, string Code, string Sheet, int HeaderStart, int HeaderEnd, int DataStart, int Width, string Table, string CoverageProperty, FinanceField[] Fields)
{
    public string[] Headers => Fields.Select(x => x.Header).ToArray();
    public string SqlTable => "src.[" + Table + "]";
}
public static class FinanceSourceProfiles
{
    public const int MaxRows = 10000;
    public const long MaxBytes = 10 * 1024 * 1024;
    // Keep the first (V1) profile as the legacy default for existing callers.
    // All ingestion jobs must choose their exact profile from the frozen batch metadata.
    public static FinanceSourceProfile Get(string source) => source == "PO_EXPORT" ? PoExport : All.FirstOrDefault(x => x.SourceCode == source)
        ?? throw new PoImportFault(404, "FINANCE_SOURCE_NOT_FOUND", "Nguồn Finance không được hỗ trợ ở màn hình này.");
    public static FinanceSourceProfile Get(string source, string profileCode) =>
        Registered.SingleOrDefault(x => x.SourceCode == source && x.Code == profileCode)
        ?? throw new PoImportFault(409, "FINANCE_PROFILE_UNSUPPORTED", "Profile Finance của batch không được bộ đọc hiện tại hỗ trợ.");
    public static readonly FinanceSourceProfile[] All = [
        new("RECEIPT_APPLICATION", "RA_ORACLE_XXARR019_V1", "in", 28, 28, 29, 29, "ReceiptApplicationLine", "ApplyDate", [
            new("ReceiptNumber", "Receipt No", 1, FinanceFieldKind.Identifier, 160, true, 1),
            new("ReceiptCurrency", "Receipt Cur", 2, FinanceFieldKind.Currency, 10, true, 2),
            new("NetReceiptAmount", "Net Receipt AMT", 3, FinanceFieldKind.Number, 0, false, 3),
            new("BankCharge", "Bank Charge", 4, FinanceFieldKind.Number, 0, false, 4),
            new("ReceiptDate", "Reeipt Date", 5, FinanceFieldKind.Date, 0, true, 5),
            new("ReceiptGlDate", "Receipt GL Date", 6, FinanceFieldKind.Date, 0, false, 6),
            new("CustomerNo", "Customer no", 7, FinanceFieldKind.Identifier, 120, false, 7),
            new("CustomerName", "Customer name", 8, FinanceFieldKind.Text, 300, false, 8),
            new("CustomerLocation", "Customer location", 9, FinanceFieldKind.Identifier, 200, false, 9),
            new("RemittanceBankAccount", "Remittance Bank Account", 10, FinanceFieldKind.Text, 300, false, 10),
            new("BankGlAccount", "Bank GL Account", 11, FinanceFieldKind.Identifier, 250, false, 11),
            new("ApplyType", "Apply Type", 12, FinanceFieldKind.Text, 100, false, 12),
            new("AdjustmentActivityName", "Adjustment / Receipt Write Off - Activity Name", 13, FinanceFieldKind.Text, 350, false, 13),
            new("ApplyTo", "Apply to", 14, FinanceFieldKind.Identifier, 200, true, 14),
            new("InvoiceDate", "Invoice date", 15, FinanceFieldKind.Date, 0, false, 15),
            new("ApplyDate", "Apply date", 16, FinanceFieldKind.Date, 0, true, 16),
            new("OriginalInvoiceAmount", "Original Inv Amount", 17, FinanceFieldKind.Number, 0, false, 17),
            new("AmountApplied", "Amount Applied", 18, FinanceFieldKind.Number, 0, true, 18),
            new("FunctionalAmountApplied", "Functional Amount Applied", 19, FinanceFieldKind.Number, 0, false, 19),
            new("TransactionCurrency", "Trans Cur", 20, FinanceFieldKind.Currency, 10, false, 20),
            new("BalanceDue", "Balance Due", 21, FinanceFieldKind.Number, 0, false, 21),
            new("CustomerNumberApplied", "Customer number", 22, FinanceFieldKind.Identifier, 120, false, 22),
            new("CustomerLocationApplied", "Customer location", 23, FinanceFieldKind.Identifier, 200, false, 23),
            new("ApplyGlDate", "Apply GL date", 24, FinanceFieldKind.Date, 0, false, 24),
            new("GlAccount", "GL Account", 25, FinanceFieldKind.Identifier, 250, false, 25),
            new("ExchangeGainLoss", "Exchangegain/loss", 26, FinanceFieldKind.Number, 0, false, 26),
            new("ReferenceNumber", "reference no", 27, FinanceFieldKind.Identifier, 250, false, 27),
            new("DaysLate", "Days late", 28, FinanceFieldKind.Number, 0, false, 28),
            new("ChargebackAdjustmentNumber", "Chargeback  /adjustment no.", 29, FinanceFieldKind.Identifier, 250, false, 29),
        ]),
        new("AP_REPORT", "AP_ORACLE_XXAPR017_V1", "AP report", 1, 3, 4, 30, "ApReportLine", "GlDate", [
            new("OperatingUnit", "Operating Unit", 1, FinanceFieldKind.Text, 200, true, 1),
            new("TradingPartner", "Trading Partner", 2, FinanceFieldKind.Text, 300, false, 2),
            new("SupplierNumber", "Supplier Num", 3, FinanceFieldKind.Identifier, 120, true, 3),
            new("SupplierSiteName", "Supplier Site Name", 4, FinanceFieldKind.Identifier, 200, false, 4),
            new("PayeeName", "Payee Name", 5, FinanceFieldKind.Text, 300, false, 5),
            new("InvoiceType", "Invoice Type", 6, FinanceFieldKind.Text, 80, false, 6),
            new("InvoiceNumber", "Invoice Num", 7, FinanceFieldKind.Identifier, 200, true, 7),
            new("InvoiceGrossAmount", "Invoice Amount (Gross)", 8, FinanceFieldKind.Number, 0, true, 8),
            new("FunctionalAmount", "Functional Amount", 9, FinanceFieldKind.Number, 0, false, 9),
            new("HeaderTaxAmount", "Tax Amount (Header)", 10, FinanceFieldKind.Number, 0, false, 10),
            new("WithheldAmount", "Withheld Amount", 11, FinanceFieldKind.Number, 0, false, 11),
            new("PrepaidAmount", "Prepaid Amount", 12, FinanceFieldKind.Number, 0, false, 12),
            new("ExchangeRate", "Exchange Rate", 13, FinanceFieldKind.Number, 0, false, 13),
            new("LiabilityAccount", "Liability Account", 14, FinanceFieldKind.Identifier, 250, false, 14),
            new("InvoiceDescription", "Invoice Description", 15, FinanceFieldKind.Text, 2000, false, 15),
            new("PayGroup", "Pay Group", 16, FinanceFieldKind.Text, 120, false, 16),
            new("BatchName", "Batch Name", 17, FinanceFieldKind.Identifier, 200, false, 17),
            new("DocumentSequence", "Document Sequence", 18, FinanceFieldKind.Identifier, 120, false, 18),
            new("GlDate", "GL Date", 19, FinanceFieldKind.Date, 0, true, 19),
            new("InvoiceDate", "Invoice Date", 20, FinanceFieldKind.Date, 0, false, 20),
            new("TermsDate", "Terms Date", 21, FinanceFieldKind.Date, 0, false, 21),
            new("PaymentTerms", "Terms", 22, FinanceFieldKind.Text, 250, false, 22),
            new("DueDate", "Due Date", 23, FinanceFieldKind.Date, 0, false, 23),
            new("InvoiceCurrency", "Invoice Curr", 24, FinanceFieldKind.Currency, 10, true, 24),
            new("PaymentCurrency", "Payment Curr", 25, FinanceFieldKind.Currency, 10, false, 25),
            new("RemainingAmount", "Invoice Remaining Amount", 26, FinanceFieldKind.Number, 0, false, 26),
            new("InvoiceHold", "Invoice hold", 27, FinanceFieldKind.Text, 120, false, 27),
            new("HoldName", "Hold Name", 28, FinanceFieldKind.Text, 200, false, 28),
            new("HoldReason", "Hold Reason", 29, FinanceFieldKind.Text, 2000, false, 29),
            new("InvoiceStatus", "Invoice Status", 30, FinanceFieldKind.Text, 120, false, 30),
        ]),
        new("SUPPLIER_PAYMENT_REGISTER", "PAYMENT_ORACLE_XXAPR015_V1", "in", 15, 17, 19, 26, "SupplierPaymentLine", "PaymentDate", [
            new("AccountName", "Account Name", 1, FinanceFieldKind.Text, 200, false, 1),
            new("SupplierNumber", "Supplier Number", 2, FinanceFieldKind.Identifier, 120, true, 2),
            new("SupplierName", "Supplier Name", 4, FinanceFieldKind.Text, 300, false, 4),
            new("SupplierSite", "Supplier Site", 5, FinanceFieldKind.Identifier, 200, false, 5),
            new("AlternateSiteName", "Alternate Site Name", 8, FinanceFieldKind.Text, 300, false, 8),
            new("PaymentDate", "Payment Date", 9, FinanceFieldKind.Date, 0, true, 9),
            new("PaymentCurrency", "Payment Curr.", 10, FinanceFieldKind.Currency, 10, true, 10),
            new("PaymentMethod", "Payment Method", 11, FinanceFieldKind.Text, 120, false, 11),
            new("InvoiceNumber", "Invoice Number", 12, FinanceFieldKind.Identifier, 200, true, 12),
            new("VoucherNumber", "Voucher Number", 13, FinanceFieldKind.Identifier, 120, false, 13),
            new("InvoiceDate", "Invoice Date", 14, FinanceFieldKind.Date, 0, false, 14),
            new("GlDate", "GL Date", 15, FinanceFieldKind.Date, 0, false, 15),
            new("InvoiceAmount", "Invoice Amount", 17, FinanceFieldKind.Number, 0, false, 17),
            new("PaymentAmount", "Payment Amount", 18, FinanceFieldKind.Number, 0, true, 18),
            new("FunctionalAmount", "Functional Amount", 19, FinanceFieldKind.Number, 0, false, 19),
            new("DiscountAmount", "Discount Amount", 20, FinanceFieldKind.Number, 0, false, 20),
            new("PaymentDocumentNumber", "Payment doc.Num", 21, FinanceFieldKind.Identifier, 120, true, 21),
            new("PaymentVoucherNumber", "Payment VoucherNumber", 22, FinanceFieldKind.Identifier, 120, false, 22),
            new("Ppr", "PPR", 23, FinanceFieldKind.Text, 300, false, 23),
            new("VoidStatus", "Void Status", 24, FinanceFieldKind.Text, 40, false, 24),
            new("PayeeName", "Payee Name", 25, FinanceFieldKind.Text, 300, false, 26),
        ]),
        new("EX_USD", "EX_USD_WORKBOOK_V1", "2026 USD", 2, 2, 3, 10, "ExchangeUsdLine", "BankDate", [
            new("InvoiceNumber", "Invoice No.", 1, FinanceFieldKind.Identifier, 200, true, 1),
            new("InvoiceDate", "Invoice Date", 2, FinanceFieldKind.Date, 0, false, 2),
            new("InvoiceAmount", "Invoice Amount", 3, FinanceFieldKind.Number, 0, true, 3),
            new("PoNumber", "PO Number", 4, FinanceFieldKind.Identifier, 300, false, 4),
            new("CustomsDeclaration", "Customs Declaration", 5, FinanceFieldKind.Identifier, 300, false, 5),
            new("CustomsDeclarationDate", "Date Customs Declaration", 6, FinanceFieldKind.Date, 0, false, 6),
            new("BankReference", "Bank", 7, FinanceFieldKind.Identifier, 200, false, 7),
            new("BankDate", "Date", 8, FinanceFieldKind.Date, 0, true, 8),
            new("SupplierName", "Supplier", 9, FinanceFieldKind.Text, 300, false, 9),
            new("AfsPaymentReference", "Chứng từ thanh toán AFS", 10, FinanceFieldKind.Identifier, 200, false, 10),
        ]),
        new("EX_VND", "EX_VND_WORKBOOK_V1", "2026 VND", 1, 1, 2, 7, "ExchangeVndLine", "BankDate", [
            new("BankDocument", "Chứng từ ngân hàng", 1, FinanceFieldKind.Identifier, 300, false, 1),
            new("BankDate", "Ngày ngân hàng", 2, FinanceFieldKind.Date, 0, true, 2),
            new("Description", "Nội dung", 3, FinanceFieldKind.Text, 4000, false, 3),
            new("PaymentAmount", "Số tiền thanh toán", 4, FinanceFieldKind.Number, 0, true, 4),
            new("InvoiceReference", "Hóa đơn", 5, FinanceFieldKind.Identifier, 500, false, 5),
            new("AfsPaymentReference", "Chứng từ thanh toán AFS", 6, FinanceFieldKind.Identifier, 200, false, 6),
            new("BankPaymentReference", "Chứng từ thanh toán ngân hàng", 7, FinanceFieldKind.Identifier, 300, false, 7),
        ]),
        // New Finance handoff 2026-11-12: 7 columns, header row 1, PO/declaration removed.
        // These omitted typed columns remain NULL in the existing SQL table.
        new("EX_USD", "EX_USD_WORKBOOK_V2", "2026 USD", 1, 1, 2, 7, "ExchangeUsdLine", "BankDate", [
            new("InvoiceNumber", "Invoice No.", 1, FinanceFieldKind.Identifier, 200, true, 1),
            new("InvoiceDate", "Invoice Date", 2, FinanceFieldKind.Date, 0, false, 2),
            new("InvoiceAmount", "Invoice Amount", 3, FinanceFieldKind.Number, 0, true, 3),
            new("BankReference", "Bank", 4, FinanceFieldKind.Identifier, 200, false, 4),
            new("BankDate", "Date", 5, FinanceFieldKind.Date, 0, true, 5),
            new("SupplierName", "Supplier", 6, FinanceFieldKind.Text, 300, false, 6),
            new("AfsPaymentReference", "Chứng từ thanh toán AFS", 7, FinanceFieldKind.Identifier, 200, false, 7),
        ]),
        // New Finance handoff 2026-11-12: 6 columns, bank-payment reference removed.
        new("EX_VND", "EX_VND_WORKBOOK_V2", "2026 VND", 1, 1, 2, 6, "ExchangeVndLine", "BankDate", [
            new("BankDocument", "Chứng từ ngân hàng", 1, FinanceFieldKind.Identifier, 300, false, 1),
            new("BankDate", "Ngày ngân hàng", 2, FinanceFieldKind.Date, 0, true, 2),
            new("Description", "Nội dung", 3, FinanceFieldKind.Text, 4000, false, 3),
            new("PaymentAmount", "Số tiền thanh toán", 4, FinanceFieldKind.Number, 0, true, 4),
            new("InvoiceReference", "Hóa đơn", 5, FinanceFieldKind.Identifier, 500, false, 5),
            new("AfsPaymentReference", "Chứng từ thanh toán AFS", 6, FinanceFieldKind.Identifier, 200, false, 6),
        ]),
    ];
    // Physical variant of the same approved 21-field logical contract. Not a new template version.
    internal const string SupplierCompactSheet = "XXAPR015___Supplier_Payment_Re_";
    internal static FinanceSourceProfile SupplierCompact(FinanceSourceProfile p)
    {
        if(p.SourceCode!="SUPPLIER_PAYMENT_REGISTER" || p.Code!="PAYMENT_ORACLE_XXAPR015_V1")
            throw new InvalidDataException("Unexpected supplier profile.");
        return p with { Sheet=SupplierCompactSheet, HeaderStart=15, HeaderEnd=15, DataStart=17, Width=25,
            Fields=p.Fields.Select(f=>f with {
                Column=f.Column>=8 && f.Column<=24 ? f.Column-1 : f.Column,
                HeaderColumn=f.Column>=8 && f.Column<=24 ? f.Column-1 : f.Column
            }).ToArray() };
    }
    internal static string SupplierCompactHeader(FinanceField f) => f.Property switch {
        "AccountName"=>"AccountName", "SupplierNumber"=>"SupplierNum", "SupplierName"=>"SupplierName",
        "SupplierSite"=>"SupplierSite", "AlternateSiteName"=>"Alt SiteName", "PaymentDate"=>"PaymentDate",
        "PaymentCurrency"=>"PaymentCurr.", "PaymentMethod"=>"PaymentMethod", "InvoiceNumber"=>"InvNum",
        "VoucherNumber"=>"Voucher Num", "PaymentDocumentNumber"=>"Pmt doc.Num",
        "PaymentVoucherNumber"=>"Pmt VoucherNum", _=>f.Header
    };
    public static string ManualSheet(string source) => source switch {
        "SUPPLIER_PAYMENT_REGISTER" => "FinLog_SPR_Input", "AP_REPORT" => "FinLog_AP_Input",
        "RECEIPT_APPLICATION" => "FinLog_RA_Input", "EX_USD" => "FinLog_USD_Input", "EX_VND" => "FinLog_VND_Input",
        _ => throw new InvalidDataException("Unsupported manual input source.")
    };
    // PO_EXPORT already has its canonical row-one layout; do not invent a manual sheet.
    public static FinanceSourceProfile DownloadTemplate(FinanceSourceProfile p, bool legacySupplier = false) =>
        p.Code == PoExportCode ? p : p.SourceCode == "SUPPLIER_PAYMENT_REGISTER"
            ? SupplierPasteInput(p, legacySupplier) : ManualInput(p);
    public static FinanceSourceProfile ManualInput(FinanceSourceProfile p)
    {
        if(!FinanceWorkbookFormats.IsCurrent(p)) throw new InvalidDataException("Manual input requires a current profile.");
        // Preserve the compact Oracle SPR column positions (including unused columns).
        if(p.SourceCode=="SUPPLIER_PAYMENT_REGISTER") {
            p=SupplierCompact(p);
            p=p with { Fields=p.Fields.Select(f=>f with { Header=SupplierCompactHeader(f) }).ToArray() };
        }
        return p with { Sheet=ManualSheet(p.SourceCode), HeaderStart=1, HeaderEnd=1, DataStart=2,
            Fields=p.Fields.Select(f=>f with { HeaderColumn=f.Column }).ToArray() };
    }
    // Explicit paste layouts: no inference from transaction values. Keep HF4 sheet intact.
    public const string SprCompactManualSheet = "FinLog_SPR_Compact_Input";
    public const string SprLegacyManualSheet = "FinLog_SPR_Legacy_Input";
    public static bool IsManualSheet(FinanceSourceProfile p,string sheet) =>
        sheet==ManualSheet(p.SourceCode) || p.SourceCode=="SUPPLIER_PAYMENT_REGISTER" &&
        (sheet==SprCompactManualSheet || sheet==SprLegacyManualSheet);
    public static FinanceSourceProfile SupplierPasteInput(FinanceSourceProfile p,bool legacy)
    {
        if(p.SourceCode!="SUPPLIER_PAYMENT_REGISTER" || p.Code!="PAYMENT_ORACLE_XXAPR015_V1")throw new InvalidDataException("Unexpected supplier profile.");
        if(!legacy)p=SupplierCompact(p);
        return p with {Sheet=legacy?SprLegacyManualSheet:SprCompactManualSheet,HeaderStart=1,HeaderEnd=1,DataStart=2,
            Fields=p.Fields.Select(f=> {var col=!legacy&&f.Property=="PayeeName"?24:f.Column;
                return f with {Column=col,HeaderColumn=col,Header=legacy?f.Header:SupplierCompactHeader(f)};}).ToArray()};
    }
    public const string MonthlyRaCode = "RA_ORACLE_XXARR019_V2_MONTHLY";
    // Same physical layout, different mandatory business date. Never mutate V1.
    public static readonly FinanceSourceProfile MonthlyRa = All.Single(p=>p.SourceCode=="RECEIPT_APPLICATION") with {
        Code=MonthlyRaCode, CoverageProperty="ApplyGlDate",
        Fields=All.Single(p=>p.SourceCode=="RECEIPT_APPLICATION").Fields.Select(f=>f.Property=="ApplyGlDate" ? f with { Required=true } : f).ToArray()
    };
    public const string CorrectedMonthlyRaCode = "RA_ORACLE_XXARR019_V3_MONTHLY";
    // Oracle corrected E28 from Reeipt Date to Receipt Date. Keep V1 and V2 immutable.
    public static readonly FinanceSourceProfile CorrectedMonthlyRa = MonthlyRa with {
        Code=CorrectedMonthlyRaCode,
        Fields=MonthlyRa.Fields.Select(f=>f.Property=="ReceiptDate" ? f with { Header="Receipt Date" } : f).ToArray()
    };
    public static bool IsMonthlyRa(string code) => code is MonthlyRaCode or CorrectedMonthlyRaCode;
    // Runtime lookup is enabled; active catalog and source authorization still gate API access.
    public const string PoExportCode = "PO_EXPORT_XLSX_V1_MONTHLY";
    public static readonly FinanceSourceProfile PoExport = new("PO_EXPORT", PoExportCode, "EXPORT", 1, 1, 2, 22, "PoExportLine", "CreatedDate", [
        new("SequenceReference", "STT\nNo.", 1, FinanceFieldKind.Identifier, 500, false, 1),
        new("CustomerCode", "Mã khách hàng\nCustomer code No.", 2, FinanceFieldKind.Identifier, 500, false, 2),
        new("OrderReference", "Mã đơn hàng\nSales order No.", 3, FinanceFieldKind.Identifier, 500, true, 3),
        new("CustomerName", "Tên khách hàng\nCustomer name", 4, FinanceFieldKind.Text, 4000, false, 4),
        new("Address", "Địa chỉ\nCustomer address", 5, FinanceFieldKind.Text, 4000, false, 5),
        new("TaxNumber", "Mã số thuế\nTax identification No.", 6, FinanceFieldKind.Identifier, 500, false, 6),
        new("CreatedDate", "Ngày tạo lập\nCreated date", 7, FinanceFieldKind.Date, 0, true, 7),
        new("IssuedDate", "Ngày phát hành\nIssued date", 8, FinanceFieldKind.Date, 0, false, 8),
        new("InvoiceSeries", "Ký hiệu\nInvoice code", 9, FinanceFieldKind.Identifier, 500, false, 9),
        new("InvoiceNumber", "Số hóa đơn GTGT\nInvoice No.", 10, FinanceFieldKind.Identifier, 500, false, 10),
        new("InvoiceStatus", "Trạng thái\nInvoice status", 11, FinanceFieldKind.Text, 4000, false, 11),
        new("PaymentMethod", "Hình thức thanh toán\nPayment methods", 12, FinanceFieldKind.Text, 4000, false, 12),
        new("ProductDescription", "Tên sản phẩm\nGoods description", 13, FinanceFieldKind.Text, 4000, false, 13),
        new("UnitOfMeasure", "Đơn vị tính\nUnit", 14, FinanceFieldKind.Text, 4000, false, 14),
        new("Quantity", "Số lượng\nQuantity", 15, FinanceFieldKind.Number, 0, false, 15),
        new("UnitPrice", "Đơn giá\nUnit price", 16, FinanceFieldKind.Number, 0, false, 16),
        new("Amount", "Thành tiền\nAmount", 17, FinanceFieldKind.Number, 0, false, 17),
        new("Discount", "Chiết khấu\nDiscount", 18, FinanceFieldKind.Number, 0, false, 18),
        new("VatRate", "Thuế GTGT\nVAT rate", 19, FinanceFieldKind.Text, 4000, false, 19),
        new("VatAmount", "Tiền thuế\nVAT amount", 20, FinanceFieldKind.Number, 0, false, 20),
        new("TotalAmount", "Tổng cộng\nTotal amount", 21, FinanceFieldKind.Number, 0, false, 21),
        new("NoCharge", "Không tính tiền\nStatus", 22, FinanceFieldKind.Boolean, 0, false, 22),
    ]);
    // Classification uses the fourth character of the normalized order reference.
    // Do not split composite references or infer a site from customer/invoice fields.
    public static string? ResolvePoExportSite(string? orderReference)
    {
        var order = orderReference?.Trim();
        return string.IsNullOrEmpty(order) || order.Length < 4 ? null : order[3] == 'V' ? "1000" : "6000";
    }
    public static IEnumerable<FinanceSourceProfile> Registered => All.Append(MonthlyRa).Append(CorrectedMonthlyRa).Append(PoExport);
}
