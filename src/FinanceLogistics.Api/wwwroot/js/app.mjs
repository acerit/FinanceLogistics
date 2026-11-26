import { sourceLabel, scopeLabel, sourcePath } from './ui-labels.mjs';
import { createIdentityClient } from './api-client.mjs';

const api = createIdentityClient();
const status = document.getElementById('status');
const content = document.getElementById('account');
const reload = document.getElementById('reload');
const logout = document.getElementById('logout');

async function load() {
  content.hidden = true; status.textContent = 'Checking your account and access…';
  reload.disabled = true;
  try {
    const user = await api.me();
    const sources = await api.sources();
    document.getElementById('display-name').textContent = user.displayName;
    document.getElementById('username-label').textContent = user.upn || user.username;
    document.getElementById('roles').textContent = user.roles.join(', ') || 'No assigned roles';
    document.getElementById('sites').textContent = user.sites.join(', ') || 'No data scope';
    const body = document.getElementById('source-rows'); body.replaceChildren();
    for (const source of sources) {
      const row = document.createElement('tr');
      const sourceCell = document.createElement('td');
      const path = sourcePath(source.sourceCode);
      if (path) {
        const link = document.createElement('a');
        link.href = path;
        link.textContent = sourceLabel(source.sourceCode);
        sourceCell.append(link);
      } else { sourceCell.textContent = sourceLabel(source.sourceCode); }
      row.append(sourceCell);
      for (const value of [scopeLabel(source.scopeCode), source.sites.join(', ')]) {
        const cell = document.createElement('td'); cell.textContent = value; row.append(cell);
      }
      body.append(row);
    }
    document.getElementById('empty-sources').hidden = sources.length > 0;
    content.hidden = false; status.textContent = '';
  } catch (error) {
    if (error.status === 401) {
      location.replace('/login.html?returnUrl=%2Findex.html'); return;
    }
    status.textContent = error.message + (error.correlationId ? ` Request ID: ${error.correlationId}` : '');
  } finally { reload.disabled = false; }
}

reload.addEventListener('click', load);
logout.addEventListener('click', async () => {
  logout.disabled = true;
  try { await api.logout(); location.replace('/login.html'); }
  catch (error) { status.textContent = error.message; logout.disabled = false; }
});
await load();
