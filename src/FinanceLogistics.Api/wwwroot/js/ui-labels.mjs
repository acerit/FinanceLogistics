
export const SOURCE_LABELS = Object.freeze({
    PO_UPDATED: 'PO Updated',
    AP_REPORT: 'AP Report',
    SUPPLIER_PAYMENT_REGISTER: 'Supplier Payment Register',
    EX_VND: 'Payment VND',
    EX_USD: 'Payment USD',
    RECEIPT_APPLICATION: 'Receipt Application',

    NK_1000: 'Import — Site 1000',
    NK_6000: 'Import — Site 6000',

    XK_1000: 'Export — Site 1000',
    XK_6000: 'Export — Site 6000',

    OTHER_IMPORT_1000: 'Other Import — Site 1000',
    OTHER_IMPORT_6000: 'Other Import — Site 6000',

    OTHER_EXPORT_1000: 'Other Export — Site 1000',
    OTHER_EXPORT_6000: 'Other Export — Site 6000',

    PIN_TEST_1000: 'Pin Test — Site 1000'
});

export const STATUS_LABELS = Object.freeze({
    OPEN: 'Open',
    REVIEW: 'Under Review',
    CLOSED: 'Closed',

    RECEIVED: 'Uploaded',
    VALIDATING: 'Validating',
    READY: 'Ready to Confirm',
    INVALID: 'Validation Failed',
    COMMITTED: 'Import Confirmed',
    DISCARDED: 'Discarded',

    DRAFT: 'Draft',
    APPROVED: 'Approved',
    RETIRED: 'Retired'
});

export const SCOPE_LABELS = Object.freeze({
    FINANCE_SHARED: 'Finance Shared',
    SITE_1000: 'Site 1000 — AGBS',
    SITE_6000: 'Site 6000 — CSS'
});

export const COVERAGE_LABELS = Object.freeze({
    SELECTED_MONTH: 'Selected Month',
    YEAR_TO_PERIOD: 'Year to Period',
    EXPLICIT_RANGE: 'Custom Date Range',
    AS_OF_SNAPSHOT: 'As-of Snapshot'
});

export function sourceLabel(code) {
    return SOURCE_LABELS[code] ?? code ?? 'Unknown Source';
}

export function statusLabel(code) {
    return STATUS_LABELS[code] ?? code ?? 'Unknown Status';
}

export function scopeLabel(code) {
    return SCOPE_LABELS[code] ?? code ?? 'Unknown Scope';
}

export function coverageLabel(code) {
    return COVERAGE_LABELS[code] ?? code ?? 'Unknown Coverage';
}

// Navigation is for presentation only. The API remains authoritative for access.
export function sourcePath(code) {
    if (!Object.hasOwn(SOURCE_LABELS, code)) return null;
    if (code === 'PO_UPDATED') return '/po-upload.html';
    const query = '?source=' + encodeURIComponent(code);
    if (['NK_1000', 'NK_6000'].includes(code)) return '/nk-upload.html' + query;
    if (['AP_REPORT','SUPPLIER_PAYMENT_REGISTER','EX_VND','EX_USD','RECEIPT_APPLICATION'].includes(code)) return '/finance-upload.html' + query;
    return '/trade-upload.html' + query;
}
