import { createIdentityClient } from './api-client.mjs';
import { handoffSelection, downloadHandoff, handoffErrorMessage } from './po-handoff-ui.mjs';
import { canConfirm, needsPolling, previewCells, templatePresentation, coverageLabel, permittedNkProfile } from './nk-ui-rules.mjs';
const api = createIdentityClient();
const $ = id => document.getElementById(id);
import {
    SOURCE_LABELS as sourceLabels,
    STATUS_LABELS as labels
} from './ui-labels.mjs';
let sourceCode='',base='';
$('source').addEventListener('change',()=>{handoffEpoch++;location.href=`/nk-upload.html?source=${encodeURIComponent($('source').value)}`;});
let user, requirements = [], templates = [], requirement = null, batch = null;
let policyReady=false, handoffPolicy=null, handoffBusy=false, handoffEpoch=0, handoffSessionEnding=false;
let timer, epoch = 0, previewEpoch = 0, expectedVersion = null, stale = false, busy = false;
let rowRequest=0, issueRequest=0, historyRequest=0;
let rowPage = 1, issuePage = 1, historyPage = 1, rowData = null;
function message(text, kind = '') { $('message').textContent = text; $('message').className = kind; }
function stopPolling() { clearTimeout(timer); }
function selectedTemplate() { return templates.find(t => t.templateVersionId === $('template').value); }
function permittedProfile(profile) {
  return permittedNkProfile(sourceCode,profile);
}
function selectedHandoff() {
  return handoffSelection({ sourceCode, periodId:$('period').value,
    periodCode:$('period').selectedOptions[0]?.textContent, requirement,
    policy:policyReady?handoffPolicy:null, profile:selectedTemplate()?.profile });
}
function handoffControls() {
  const selection=selectedHandoff();
  $('downloadHandoff').disabled=busy || handoffBusy || handoffSessionEnding || !selection;
  $('handoffHint').textContent=selection
    ? `${selection.site} · ${selection.sourceValue} only · ${selection.width} columns · ${selection.periodCode}. Server checks the confirmed PO version.`
    : 'Select an open monthly requirement and the current Import template.';
}
function handoffStatus(text, kind='') {
  $('handoffStatus').textContent=text; $('handoffStatus').className=kind;
}
function drawTemplate() {
  const view = templatePresentation(selectedTemplate());
  $('templateHint').textContent = view.hint;
  $('file').accept = view.accept;
  handoffEpoch++; handoffStatus(''); handoffControls();
  $('downloadTemplate').disabled = busy || !permittedProfile(selectedTemplate()?.profile);
}
function controls() {
  handoffControls();
  $('downloadTemplate').disabled = busy || !permittedProfile(selectedTemplate()?.profile);
  $('upload').disabled = busy || !policyReady || !requirement || requirement.periodStatus !== 'OPEN' || !templates.length;
  $('source').disabled=busy; $('period').disabled = busy; $('template').disabled = busy; $('file').disabled = busy;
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
      stopPolling(); stale = true; handoffSessionEnding=true; handoffEpoch++;
      message(`${errorMessage(error)} Sign in again from the dashboard, then reopen the Import page.`, 'error');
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
  if($('rawToggle').checked){
    const ordinals=[...new Set(rowData.items.flatMap(r=>r.rawCells.map(c=>c.ordinal)))].sort((a,b)=>a-b);
    const names=ordinals.map(n=>rowData.items.flatMap(r=>r.rawCells).find(c=>c.ordinal===n)?.header||`Column ${n}`);
    table('previewTable',['Row','Type',...names],rowData.items.map(row=>[row.recordNumber,row.rowKind,...ordinals.map(n=>{
      const c=row.rawCells.find(x=>x.ordinal===n);if(!c)return null;
      return `${c.cellReference||''}: ${c.text??'∅'}`+(c.formula!==null&&c.formula!==undefined?`\nFormula: ${c.formula}\nCache: ${c.cachedValue??'∅'}\nOrigin: ${c.formulaOrigin||''}`:'');
    })]));
  } else table('previewTable',['Row','Type',...headers],rowData.items.map(row=>[row.recordNumber,row.rowKind,...previewCells(row,headers,false)]));
  pager('rows', rowData);
}
async function loadRows() {
  if (!batch) return;
  const id = batch.batchId, version = previewEpoch;
  const request=++rowRequest;
  const data = await api.request(`${base}/batches/${id}/rows?page=${rowPage}`);
  if (batch?.batchId !== id || version !== previewEpoch) return;
  if(request!==rowRequest)return;
  rowData = data; drawRows();
}
async function loadIssues() {
  if (!batch) return;
  const id = batch.batchId, version = previewEpoch;
  const request=++issueRequest;
  const data = await api.request(`${base}/batches/${id}/issues?page=${issuePage}&issueCode=${encodeURIComponent($('issueCode').value)}`);
  if (batch?.batchId !== id || version !== previewEpoch) return;
  if(request!==issueRequest)return;
  table('issuesTable', ['Severity', 'Row', 'Column', 'Message', 'Code'], data.items.map(x => [x.severity, x.recordNumber ?? 'Workbook/header', x.columnName, x.message, x.issueCode]));
  pager('issues', data);
}
async function loadSummary(){
  if(!batch)return;const id=batch.batchId,version=previewEpoch;
  const data=await api.request(`${base}/batches/${id}/issues/summary`);
  if(batch?.batchId!==id||version!==previewEpoch)return;
  table('issueSummary',['Severity','Issue Code','Issue Count'],data.map(x=>[x.severity,x.issueCode,x.issueCount]));
  const selected=$('issueCode').value;
  $('issueCode').replaceChildren(new Option('All',''),...data.map(x=>new Option(`${x.issueCode} (${x.issueCount})`,x.issueCode)));
  if(data.some(x=>x.issueCode===selected))$('issueCode').value=selected;
}
async function history() {
  if (!requirement) return;
  const id = requirement.requirementId, stamp = epoch;
  const request=++historyRequest;
  const data = await api.request(`${base}/requirements/${id}/history?page=${historyPage}`);
  if (stamp !== epoch||request!==historyRequest) return;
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
  $('counts').textContent = `${batch.totalRows} transactions read · ${batch.errorCount} errors · ${batch.warningCount} warnings · Batch ID ${batch.batchId}`
    + ' · Rows with errors remain in the raw data; values are not automatically corrected.' + (batch.jobStatus === 'FAILED' ? ` · Processing incomplete: ${batch.jobErrorCode}. Resolve the technical issue before selecting Retry Validation.` : '');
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
  $('warnings').checked = false; $('issueCode').replaceChildren(new Option('All','')); $('issueSummary').replaceChildren(); controls();
  const data = await api.request(`${base}/batches/${id}`);
  if (stamp !== previewEpoch) return;
  batch = data; expectedVersion = data.requirementRowVersion; drawBatch();
  await Promise.all([loadRows(), loadIssues(), loadSummary()]);
  if (needsPolling(batch)) timer = setTimeout(() => action(() => poll(id, stamp)), 2000);
}
async function poll(id, stamp) {
  if (stamp !== previewEpoch) return;
  const data = await api.request(`${base}/batches/${id}`);
  if (stamp !== previewEpoch) return;
  // Only capture once the first usable preview is ready. Do not silently replace it afterwards.
  if (batch?.status !== 'READY' && data.status === 'READY') expectedVersion = data.requirementRowVersion;
  batch = data; drawBatch();
  if (needsPolling(data)) timer = setTimeout(() => action(() => poll(id, stamp)), 2000);
  else await Promise.all([loadRows(), loadIssues(), loadSummary(), history()]);
}
async function choosePeriod() {
  stopPolling(); const stamp = ++epoch; previewEpoch++;
  policyReady=false; handoffPolicy=null; handoffEpoch++; handoffStatus(''); $('policyRange').textContent='';
  requirement = null; batch = null; expectedVersion = null; rowData = null; historyPage = 1;
  $('issueCode').replaceChildren(new Option('All',''));
  ['previewTable', 'issuesTable', 'historyTable', 'issueSummary'].forEach(id => $(id).replaceChildren());
  $('batchSummary').textContent = 'No submission selected.'; $('counts').textContent = ''; $('coverage').textContent = '';
  $('warnings').checked = false; controls();
  const data = await api.request(`${base}/periods/${$('period').value}/requirements`);
  if (stamp !== epoch) return;
  requirements = data; requirement = data.find(x => x.sourceCode === sourceCode && x.scopeCode === `SITE_${sourceCode.slice(3)}`);
  if (!requirement) throw new Error('No submission requirement exists for this source and period.');
  const policy=await api.request(`${base}/requirements/${requirement.requirementId}/policy`);
  if(stamp!==epoch)return;
  policyReady=true; handoffPolicy=policy;
  const modes={EXPLICIT_RANGE:'Configured Range',YEAR_TO_PERIOD:'Year to Date',SELECTED_MONTH:'Selected Month'};
  $('policyRange').textContent=`${modes[policy.periodMode]||policy.periodMode}: Trx Date from ${policy.coverageStart} to before ${policy.coverageEndExclusive}. Submit a complete snapshot, not just changed rows.`;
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
$('downloadHandoff').addEventListener('click',async()=>{
  const selection=selectedHandoff();
  if (!selection || busy || handoffBusy || handoffSessionEnding) return;
  const stamp=handoffEpoch;
  const current=()=>stamp===handoffEpoch && !handoffSessionEnding && selectedHandoff()?.key===selection.key;
  handoffBusy=true; handoffControls(); handoffStatus('Requesting Finance PO Handoff…');
  try {
    if (await downloadHandoff(api,selection,current,saveBlob) && current())
      handoffStatus('Workbook download requested. Keep the Finance columns unchanged.','success');
  } catch(error) {
    if (current()) {
      if (error.status===401) { stopPolling(); stale=true; handoffSessionEnding=true; controls(); }
      handoffStatus(handoffErrorMessage(error),'error');
    }
  } finally {
    handoffBusy=false; handoffControls();
  }
});
$('downloadTemplate').addEventListener('click',()=>action(async()=>{
  const t=selectedTemplate();if(!t||busy||!permittedProfile(t.profile))return;
  saveBlob(await api.download(`${base}/templates/${encodeURIComponent(t.templateVersionId)}/file`),`${sourceCode}_template_${t.versionNo}.xlsx`);
}));
$('uploadForm').addEventListener('submit', event => { event.preventDefault(); action(async () => {
  if (busy || !policyReady || !requirement) return;
  const file = $('file').files[0]; if (!file) throw new Error('Select a file.');
  if (!file.name.toLowerCase().endsWith('.xlsx'))
    throw new Error('The Import template requires a native XLSX workbook. Select the correct file or template.');
  if (file.size > 10 * 1024 * 1024) throw new Error('The file exceeds 10 MiB.');
  busy = true; controls(); let uploaded;
  try {
    const hash = [...new Uint8Array(await crypto.subtle.digest('SHA-256', await file.arrayBuffer()))].map(x => x.toString(16).padStart(2, '0')).join('');
    const key = `nk-pending:${user.userId}:${requirement.requirementId}:${$('template').value}:${file.name}:${hash}`;
    const clientId = sessionStorage.getItem(key) || crypto.randomUUID(); sessionStorage.setItem(key, clientId);
    const form = new FormData(); form.append('file', file); form.append('templateVersionId', $('template').value); form.append('clientUploadId', clientId);
    uploaded = await api.request(`${base}/requirements/${requirement.requirementId}/uploads`, { method: 'POST', body: form });
    sessionStorage.removeItem(key); // A received success ends this logical upload attempt.
    message(`Received version ${uploaded.versionNo}. The active version has not changed.`, 'success');
  } finally { busy = false; controls(); }
  await showBatch(uploaded.batchId); await history();
}); });
$('confirm').addEventListener('click', () => action(async () => {
  if (busy || !canConfirm(batch, $('warnings').checked, stale)) return;
  const id = batch.batchId; busy = true; controls();
  try {
    await api.request(`${base}/batches/${id}/confirm`, { method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ expectedRequirementRowVersion: expectedVersion, acceptWarnings: $('warnings').checked }) });
    message('Import confirmed. This period now uses the selected version; earlier versions remain in history.', 'success');
  } finally { busy = false; controls(); }
  await showBatch(id); await history();
}));
$('retry').addEventListener('click', () => action(async () => {
  if (!batch || busy) return; const id = batch.batchId; busy = true; controls();
  try { await api.request(`${base}/batches/${id}/retry-validation`, { method: 'POST' }); }
  finally { busy = false; controls(); }
  await showBatch(id);
}));
$('original').addEventListener('click', () => action(async () => {
  if (!batch) return; const { batchId, originalName } = batch;
  saveBlob(await api.download(`${base}/batches/${batchId}/original`), originalName);
}));
$('refresh').addEventListener('click', () => { if (batch) action(() => showBatch(batch.batchId)); });
$('issueCode').addEventListener('change',()=>action(async()=>{issuePage=1;await loadIssues();}));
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
$('logout').addEventListener('click', () => action(async () => { handoffSessionEnding=true; handoffEpoch++; handoffControls(); stopPolling(); await api.logout(); location.href = '/login.html'; }));
window.addEventListener('pagehide', () => { handoffEpoch++; stopPolling(); });
window.addEventListener('pageshow', event => { if(event.persisted) location.reload(); });
await action(async () => {
  user = await api.me();
  const allowed=await api.request('/api/logistics/nk/sources');
  if(!allowed.length)throw new Error('No authorized Import sources. Contact your access administrator.');
  const requested=new URL(location.href).searchParams.get('source');
  if(requested&&!allowed.some(s=>s.sourceCode===requested))throw new Error('You do not have access to the selected source/site. Reopen /nk-upload.html to select another source.');
  sourceCode=requested||allowed[0].sourceCode;base=`/api/logistics/nk/${sourceCode}`;
  $('source').replaceChildren(...allowed.map(s=>new Option(sourceLabels[s.sourceCode]||s.sourceCode,s.sourceCode)));
  $('source').value=sourceCode;$('sourceTitle').textContent=sourceLabels[sourceCode];
  [requirements, templates] = await Promise.all([api.request(`${base}/periods`), api.request(`${base}/templates`)]);
  $('period').replaceChildren(...requirements.map(p => new Option(p.periodCode, p.periodId)));
  // Show only supported site-specific upload profiles; the server enforces requirement binding.
  templates = templates.filter(t=>permittedProfile(t.profile));
  templates.sort((a,b)=>Number(b.versionNo)-Number(a.versionNo));
  $('template').replaceChildren(...templates.map(t => new Option(templatePresentation(t).label, t.templateVersionId)));
  drawTemplate();
  if (!templates.length) message('No approved Import template. Contact IT to verify template configuration.', 'warning');
  if (requirements.length) await choosePeriod(); else message('No Import reporting period is configured.', 'warning');
});
