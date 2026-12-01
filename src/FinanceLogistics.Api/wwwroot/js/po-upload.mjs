import { STATUS_LABELS as labels } from './ui-labels.mjs';
import { createIdentityClient } from './api-client.mjs';
import { canConfirm, needsPolling, previewCells, templatePresentation, coverageLabel } from './po-ui-rules.mjs';
const api = createIdentityClient();
const $ = id => document.getElementById(id);
let user, requirements = [], templates = [], requirement = null, batch = null;
let timer, epoch = 0, previewEpoch = 0, expectedVersion = null, stale = false, busy = false;
let rowPage = 1, issuePage = 1, historyPage = 1, rowData = null;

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
  $('confirm').disabled = busy || !canConfirm(batch, $('warnings').checked, stale);
  $('refresh').disabled = busy || !batch; $('original').disabled = busy || !batch;
  $('warnings').disabled = busy || !batch || batch.status !== 'READY' || batch.warningCount === 0;
  $('retry').hidden = batch?.jobStatus !== 'FAILED'; $('retry').disabled = busy;
}
function errorMessage(error) {
  return `${error.message || 'The operation could not be completed.'}${error.code ? ` [${error.code}]` : ''}${error.correlationId ? ` · Reference ID: ${error.correlationId}` : ''}`;
}
async function action(fn) {
  try { await fn(); }
  catch (error) {
    if (error.code === 'REQUIREMENT_CHANGED') stale = true;
    message(errorMessage(error), 'error');
    if (error.status === 401) {
      stopPolling(); stale = true;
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
    : batch.status === 'COMMITTED' ? 'This historical version can be viewed and downloaded but cannot be reactivated through Confirm Import.'
    : batch.status === 'INVALID' ? 'Correct the workbook locally and upload a new submission.'
    : 'Confirmation replaces the active version for this period. Previous files and data are retained.';
  controls();
}
async function showBatch(id) {
  if (busy) return;
  stopPolling(); const stamp = ++previewEpoch;
  expectedVersion = null; stale = false; batch = null; rowData = null; rowPage = 1; issuePage = 1;
  $('warnings').checked = false; controls();
  const data = await api.request(`/api/po/batches/${id}`);
  if (stamp !== previewEpoch) return;
  batch = data; expectedVersion = data.requirementRowVersion; drawBatch();
  await Promise.all([loadRows(), loadIssues()]);
  if (needsPolling(batch)) timer = setTimeout(() => action(() => poll(id, stamp)), 2000);
}
async function poll(id, stamp) {
  if (stamp !== previewEpoch) return;
  const data = await api.request(`/api/po/batches/${id}`);
  if (stamp !== previewEpoch) return;
  // Only capture once the first usable preview is ready. Do not silently replace it afterwards.
  if (batch?.status !== 'READY' && data.status === 'READY') expectedVersion = data.requirementRowVersion;
  batch = data; drawBatch();
  if (needsPolling(data)) timer = setTimeout(() => action(() => poll(id, stamp)), 2000);
  else await Promise.all([loadRows(), loadIssues(), history()]);
}
async function choosePeriod() {
  stopPolling(); const stamp = ++epoch; previewEpoch++;
  requirement = null; batch = null; expectedVersion = null; rowData = null; historyPage = 1;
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
$('confirm').addEventListener('click', () => action(async () => {
  if (busy || !canConfirm(batch, $('warnings').checked, stale)) return;
  const id = batch.batchId; busy = true; controls();
  try {
    await api.request(`/api/po/batches/${id}/confirm`, { method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ expectedRequirementRowVersion: expectedVersion, acceptWarnings: $('warnings').checked }) });
    message('Import confirmed. This period now uses the selected version; earlier versions remain in history.', 'success');
  } finally { busy = false; controls(); }
  await showBatch(id); await history();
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
$('warnings').addEventListener('change', controls); $('rawToggle').addEventListener('change', drawRows);
for (const [prefix, getPage, setPage, load] of [
  ['rows', () => rowPage, x => rowPage = x, loadRows], ['issues', () => issuePage, x => issuePage = x, loadIssues],
  ['history', () => historyPage, x => historyPage = x, history]]) {
  $(prefix + 'Previous').addEventListener('click', () => action(async () => { setPage(Math.max(1, getPage() - 1)); await load(); }));
  $(prefix + 'Next').addEventListener('click', () => action(async () => { setPage(getPage() + 1); await load(); }));
}
$('logout').addEventListener('click', () => action(async () => { stopPolling(); await api.logout(); location.href = '/login.html'; }));
window.addEventListener('pagehide', stopPolling);
await action(async () => {
  user = await api.me();
  if (!user.roles.includes('FINANCE')) throw new Error('This page requires the FINANCE role. SYSTEM_ADMIN alone does not grant business access.');
  [requirements, templates] = await Promise.all([api.request('/api/periods'), api.request('/api/po/templates')]);
  $('period').replaceChildren(...requirements.map(p => new Option(p.periodCode, p.periodId)));
  $('template').replaceChildren(...templates.map(t => new Option(templatePresentation(t).label, t.templateVersionId)));
  drawTemplate();
  if (!templates.length) message('No approved PO template. Contact IT to verify template configuration.', 'warning');
  if (requirements.length) await choosePeriod(); else message('No PO reporting period is configured.', 'warning');
});
