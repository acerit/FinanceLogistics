import { STATUS_LABELS as labels } from './ui-labels.mjs';
import { createIdentityClient } from './api-client.mjs';
import { needsPolling, previewCells, templatePresentation, coverageLabel } from './po-ui-rules.mjs';
import { canReview, reviewMatches, releaseBody } from './po-controlled-release-ui.mjs';
const api = createIdentityClient();
const $ = id => document.getElementById(id);
let user, requirements = [], templates = [], requirement = null, batch = null;
let timer, epoch = 0, previewEpoch = 0, stale = false, busy = false;
let rowPage = 1, issuePage = 1, historyPage = 1, rowData = null;
let review = null, reviewTimer;
function clearReview() {
  clearTimeout(reviewTimer); review = null; $('releasePanel').hidden = true;
  for (const id of ['reviewPeriod','reviewTotals','reviewImpact','warnings']) $(id).checked = false;
  $('revisionReason').value = ''; $('releaseSummary').textContent = '';
  for (const id of ['releaseImpact','releaseCoverage','releaseTotals','releaseWarnings']) $(id).replaceChildren();
}
function acknowledgement() {
  return { periodAndCompleteness:$('reviewPeriod').checked, controlTotals:$('reviewTotals').checked,
    warningsAndRelease:$('reviewImpact').checked, acceptWarnings:$('warnings').checked, revisionReason:$('revisionReason').value };
}
function drawReview() {
  $('releasePanel').hidden = false;
  $('releaseSummary').textContent = `${review.period} · ${review.firstRelease ? 'FIRST RELEASE' : review.requiresReason ? 'REVISION' : 'NO CHANGE'} · expires ${new Date(review.expiresAtUtc).toLocaleTimeString('en-GB')}`;
  table('releaseImpact',['Site','Current version','Proposed version','Current rows','New rows','Matched','Removed','Added','Action'],review.impact.map(x=>[x.siteCode,x.currentVersion||'None',x.proposedVersion,x.currentRows,x.proposedRows,x.matchedRows,x.removedRows,x.addedRows,x.requiresRelease?'New release':'Retain release']));
  table('releaseCoverage',['Site','Rows','First date','Last date','Receipt texts','Missing receipts','Invoice texts','Missing invoices'],review.controls.map(x=>[x.siteCode,x.rows,x.firstTransactionDate,x.lastTransactionDate,x.distinctReceiptNumberTexts,x.missingReceiptNumber,x.distinctInvoiceNumberTexts,x.missingInvoiceNumber]));
  const amount = a => `${a.sum ?? 'No amount'} · present ${a.present} / missing ${a.missing} / negative ${a.negative}`;
  table('releaseTotals',['Site','PO currency text','Rows','Invoice amount (line sum)','Purchase functional (line sum)','Invoice functional (line sum)'],review.controls.flatMap(x=>x.currencies.map(y=>[x.siteCode,y.poCurrency??'(NULL)',y.rows,amount(y.invoiceAmount),amount(y.purchaseFunctionalAmount),amount(y.invoiceFunctionalAmount)])));
  table('releaseWarnings',['Warning code','Count'],review.warnings.map(x=>[x.code,x.count]));
  $('revisionReasonLabel').hidden = !review.requiresReason;
  reviewTimer=setTimeout(()=>{clearReview();message('Review expired. Load the Finance review again.','warning');controls();},Math.max(0,Date.parse(review.expiresAtUtc)-Date.now()));
}


function message(text, kind = '') { $('message').textContent = text; $('message').className = kind; }
function stopPolling() { clearTimeout(timer); }
function selectedTemplate() { return templates.find(t => t.templateVersionId === $('template').value); }
function drawTemplate() {
  const view = templatePresentation(selectedTemplate());
  $('templateHint').textContent = view.hint;
  $('file').accept = view.accept;
  $('templateDownload').hidden = !view.allowCsvDownload;
}
function controls() {
  $('upload').disabled = busy || !requirement || requirement.periodStatus !== 'OPEN' || !templates.length;
  $('period').disabled = busy; $('template').disabled = busy; $('file').disabled = busy;
  $('releaseReview').disabled = busy || !canReview(batch,stale);
  $('confirm').disabled = busy || !releaseBody(batch,review,acknowledgement(),stale);
  for(const id of ['reviewPeriod','reviewTotals','reviewImpact','revisionReason']) $(id).disabled=busy || !review;
  $('logout').disabled=busy;
  $('refresh').disabled = busy || !batch; $('original').disabled = busy || !batch;
  $('warnings').disabled = busy || !review || review.warningCount === 0;
  $('retry').hidden = batch?.jobStatus !== 'FAILED'; $('retry').disabled = busy;
}
function errorMessage(error) {
  return `${error.message || 'The operation could not be completed.'}${error.code ? ` [${error.code}]` : ''}${error.correlationId ? ` · Reference ID: ${error.correlationId}` : ''}`;
}
async function action(fn) {
  try { await fn(); }
  catch (error) {
    if (error.code === 'REQUIREMENT_CHANGED' || error.code === 'PO_RELEASE_REVIEW_STALE') { stale = true; clearReview(); }
    message(errorMessage(error), 'error');
    if (error.status === 401) {
      stopPolling(); stale = true; clearReview();
      message(`${errorMessage(error)} Sign in again from the dashboard, then reopen the PO page.`, 'error');
    }
    controls();
  }
}
function table(target, headers, rows) {
  const element = document.createElement('table');
  const head = element.createTHead().insertRow();
  headers.forEach(text => { const th = document.createElement('th'); th.scope = 'col'; th.textContent = text; head.append(th); });
  const body = element.createTBody();
  rows.forEach(values => {
    const tr = body.insertRow();
    values.forEach(value => {
      const td = tr.insertCell();
      if (value instanceof Node) td.append(value);
      else { td.textContent = value === null || value === undefined || value === '' ? '—' : String(value); if (td.textContent.length > 65) td.className = 'long'; }
    });
  });
  $(target).replaceChildren(element);
}
function pager(prefix, data) {
  $(prefix + 'Previous').disabled = data.page <= 1;
  $(prefix + 'Next').disabled = data.page * data.pageSize >= data.total;
  $(prefix + 'Page').textContent = `${data.total} items · Page ${data.page}`;
}
function drawRows() {
  if (!rowData) { $('previewTable').replaceChildren(); return; }
  const headers = batch?.headers || templates[0]?.headers || [];
  table('previewTable', ['Row', ...headers], rowData.items.map(row => [row.recordNumber, ...previewCells(row, headers, $('rawToggle').checked)]));
  pager('rows', rowData);
}
async function loadRows() {
  if (!batch) return;
  const id = batch.batchId, version = previewEpoch;
  const data = await api.request(`/api/po/batches/${id}/rows?page=${rowPage}`);
  if (batch?.batchId !== id || version !== previewEpoch) return;
  rowData = data; drawRows();
}
async function loadIssues() {
  if (!batch) return;
  const id = batch.batchId, version = previewEpoch;
  const data = await api.request(`/api/po/batches/${id}/issues?page=${issuePage}`);
  if (batch?.batchId !== id || version !== previewEpoch) return;
  table('issuesTable', ['Severity', 'Row', 'Column', 'Message', 'Code'], data.items.map(x => [x.severity, x.recordNumber ?? 'Workbook/header', x.columnName, x.message, x.issueCode]));
  pager('issues', data);
}
async function history() {
  if (!requirement) return;
  const id = requirement.requirementId, stamp = epoch;
  const data = await api.request(`/api/po/requirements/${id}/history?page=${historyPage}`);
  if (stamp !== epoch) return;
  table('historyTable', ['Version', 'File', 'Status', 'Active', 'Rows / Errors / Warnings', 'Uploaded At', 'View'], data.items.map(item => {
    const button = document.createElement('button'); button.type = 'button'; button.textContent = 'Open';
    button.addEventListener('click', () => action(() => showBatch(item.batchId)));
    return [item.versionNo, item.originalName, labels[item.status] || item.status, item.isCurrent ? 'Yes' : '',
      `${item.totalRows} / ${item.errorCount} / ${item.warningCount}`, new Date(item.uploadedAtUtc).toLocaleString('en-GB'), button];
  }));
  pager('history', data);
}
function drawBatch() {
  $('batchSummary').textContent = `Version ${batch.versionNo} · ${batch.originalName} · ${labels[batch.status] || batch.status}${batch.isCurrent ? ' · ACTIVE VERSION' : ''}`;
  $('coverage').textContent = coverageLabel(batch);
  $('counts').textContent = `${batch.totalRows} rows read · ${batch.errorCount} errors · ${batch.warningCount} warnings · Batch ID ${batch.batchId}`
    + (batch.jobStatus === 'FAILED' ? ` · Processing incomplete: ${batch.jobErrorCode}. Resolve the technical issue before selecting Retry Validation.` : '');
  $('active').textContent = batch.activeBatchId ? `Batch ID ${batch.activeBatchId}` : 'No confirmed version';
  $('confirmHint').textContent = batch.isCurrent ? 'This is the active version. Upload a revised workbook above if needed.'
    : batch.status === 'COMMITTED' ? 'This historical version can be viewed and downloaded but cannot be reactivated through controlled release.'
    : batch.status === 'INVALID' ? 'Correct the workbook locally and upload a new submission.'
    : 'Load the Finance review for this READY monthly submission. Prior releases remain in history.';
  controls();
}
async function showBatch(id) {
  if (busy) return;
  stopPolling(); clearReview(); $('releaseResult').textContent = ''; const stamp = ++previewEpoch;
  stale = false; batch = null; rowData = null; rowPage = 1; issuePage = 1;
  $('warnings').checked = false; controls();
  const data = await api.request(`/api/po/batches/${id}`);
  if (stamp !== previewEpoch) return;
  batch = data; drawBatch();
  await Promise.all([loadRows(), loadIssues()]);
  if (needsPolling(batch)) timer = setTimeout(() => action(() => poll(id, stamp)), 2000);
}
async function poll(id, stamp) {
  if (stamp !== previewEpoch) return;
  const data = await api.request(`/api/po/batches/${id}`);
  if (stamp !== previewEpoch) return;
  batch = data; drawBatch();
  if (needsPolling(data)) timer = setTimeout(() => action(() => poll(id, stamp)), 2000);
  else await Promise.all([loadRows(), loadIssues(), history()]);
}
async function choosePeriod() {
  stopPolling(); clearReview(); $('releaseResult').textContent = ''; const stamp = ++epoch; previewEpoch++;
  requirement = null; batch = null; rowData = null; historyPage = 1;
  ['previewTable', 'issuesTable', 'historyTable'].forEach(id => $(id).replaceChildren());
  $('batchSummary').textContent = 'No submission selected.'; $('counts').textContent = ''; $('coverage').textContent = '';
  $('warnings').checked = false; controls();
  const data = await api.request(`/api/periods/${$('period').value}/requirements`);
  if (stamp !== epoch) return;
  requirements = data; requirement = data.find(x => x.sourceCode === 'PO_UPDATED' && x.scopeCode === 'FINANCE_SHARED');
  if (!requirement) throw new Error('No PO submission requirement exists for this period.');
  $('active').textContent = requirement.activeBatchId ? `Version ${requirement.activeVersionNo} · ID ${requirement.activeBatchId}` : 'No confirmed version';
  $('periodStatus').textContent = labels[requirement.periodStatus] || requirement.periodStatus;
  $('deadline').textContent = requirement.dueAtUtc ? `Due Date: ${new Date(requirement.dueAtUtc).toLocaleString('en-GB', { timeZone: 'Asia/Ho_Chi_Minh' })} (Vietnam time).` : 'No due date configured.';
  controls(); await history();
}
function saveBlob(blob, name) {
  const link = document.createElement('a'); const url = URL.createObjectURL(blob);
  link.href = url; link.download = name; document.body.append(link); link.click(); link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}
$('uploadForm').addEventListener('submit', event => { event.preventDefault(); action(async () => {
  if (busy || !requirement) return;
  const file = $('file').files[0]; if (!file) throw new Error('Select a file.');
  if (['PO_FINANCE_XLSX_V1', 'PO_FINANCE_XLSX_V2_PRODUCT_LINE'].includes(selectedTemplate()?.profile) && !file.name.toLowerCase().endsWith('.xlsx'))
    throw new Error('The PO Finance template requires a native XLSX workbook. Select the correct file or template.');
  if (file.size > 10 * 1024 * 1024) throw new Error('The file exceeds 10 MiB.');
  busy = true; controls(); let uploaded;
  try {
    const hash = [...new Uint8Array(await crypto.subtle.digest('SHA-256', await file.arrayBuffer()))].map(x => x.toString(16).padStart(2, '0')).join('');
    const key = `po-pending:${user.userId}:${requirement.requirementId}:${$('template').value}:${file.name}:${hash}`;
    const clientId = sessionStorage.getItem(key) || crypto.randomUUID(); sessionStorage.setItem(key, clientId);
    const form = new FormData(); form.append('file', file); form.append('templateVersionId', $('template').value); form.append('clientUploadId', clientId);
    uploaded = await api.request(`/api/po/requirements/${requirement.requirementId}/uploads`, { method: 'POST', body: form });
    sessionStorage.removeItem(key); // A received success ends this logical upload attempt.
    message(`Received version ${uploaded.versionNo}. The active version has not changed.`, 'success');
  } finally { busy = false; controls(); }
  await showBatch(uploaded.batchId); await history();
}); });
$('releaseReview').addEventListener('click',()=>action(async()=>{
  if(busy||!canReview(batch,stale)) return;
  clearReview(); const id=batch.batchId, stamp=previewEpoch, periodStamp=epoch;
  busy=true; controls();
  try {
    const data=await api.request(`/api/po/batches/${id}/release-review`);
    if(stamp!==previewEpoch||periodStamp!==epoch||data?.period!==$('period').selectedOptions[0]?.text||!reviewMatches(batch,data)) throw new Error('Review context changed. Refresh the submission.');
    review=data; drawReview();
  } catch(error) { clearReview(); throw error; }
  finally {busy=false;controls();}
}));
$('confirm').addEventListener('click', () => action(async () => {
  const body=releaseBody(batch,review,acknowledgement(),stale);
  if (busy || !body) return;
  const id=batch.batchId; busy=true; controls();
  let result;
  try {
    result=await api.request(`/api/po/batches/${id}/confirm`, {method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(body)});
  } catch(error) {
    stale=true;
    message('Release result is not confirmed. Refresh the submission before retrying. '+errorMessage(error),'error');
    return;
  } finally {clearReview();busy=false;controls();}
  await showBatch(id); await history();
  message(`Finance release ${result.action} confirmed. Review ${result.reviewId}. Logistics download remains disabled.`,'success');
  $('releaseResult').textContent=result.sites.map(x=>`Site ${x.siteCode}: V${x.version}, Release ${x.releaseId}, ${x.rows} rows`).join(' · ');
}));
$('retry').addEventListener('click', () => action(async () => {
  if (!batch || busy) return; const id = batch.batchId; busy = true; controls();
  try { await api.request(`/api/po/batches/${id}/retry-validation`, { method: 'POST' }); }
  finally { busy = false; controls(); }
  await showBatch(id);
}));
$('original').addEventListener('click', () => action(async () => {
  if (!batch) return; const { batchId, originalName } = batch;
  saveBlob(await api.download(`/api/po/batches/${batchId}/original`), originalName);
}));
$('templateDownload').addEventListener('click', () => {
  const template = selectedTemplate();
  if (templatePresentation(template).allowCsvDownload) saveBlob(new Blob(['\uFEFF' + template.headers.join(',') + '\r\n'], { type: 'text/csv;charset=utf-8' }), 'PO_UPDATED_Template_DEV.csv');
});
$('refresh').addEventListener('click', () => { if (batch) action(() => showBatch(batch.batchId)); });
$('historyRefresh').addEventListener('click', () => action(history));
$('period').addEventListener('change', () => action(choosePeriod));
$('template').addEventListener('change', drawTemplate);
for(const id of ['warnings','reviewPeriod','reviewTotals','reviewImpact']) $(id).addEventListener('change', controls);
$('revisionReason').addEventListener('input',controls); $('rawToggle').addEventListener('change', drawRows);
for (const [prefix, getPage, setPage, load] of [
  ['rows', () => rowPage, x => rowPage = x, loadRows], ['issues', () => issuePage, x => issuePage = x, loadIssues],
  ['history', () => historyPage, x => historyPage = x, history]]) {
  $(prefix + 'Previous').addEventListener('click', () => action(async () => { setPage(Math.max(1, getPage() - 1)); await load(); }));
  $(prefix + 'Next').addEventListener('click', () => action(async () => { setPage(getPage() + 1); await load(); }));
}
$('logout').addEventListener('click', () => action(async () => { stopPolling(); clearReview(); await api.logout(); location.href = '/login.html'; }));
window.addEventListener('pagehide',()=>{stopPolling();clearReview();previewEpoch++;controls();});
await action(async () => {
  user = await api.me();
  if (!user.roles.includes('FINANCE') && !user.roles.includes('SYSTEM_ADMIN')) throw new Error('This page requires Finance or Administrator access.');
  [requirements, templates] = await Promise.all([api.request('/api/periods'), api.request('/api/po/templates')]);
  $('period').replaceChildren(...requirements.map(p => new Option(p.periodCode, p.periodId)));
  $('template').replaceChildren(...templates.map(t => new Option(templatePresentation(t).label, t.templateVersionId)));
  drawTemplate();
  if (!templates.length) message('No approved PO template. Contact IT to verify template configuration.', 'warning');
  if (requirements.length) await choosePeriod(); else message('No PO reporting period is configured.', 'warning');
});
