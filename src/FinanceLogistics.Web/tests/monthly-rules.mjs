import assert from 'node:assert/strict';
import {SOURCES,validateDate,apiBase,periodBase} from '../src/sources.ts';
import {sourceLabel,sourcePath} from '../../FinanceLogistics.Api/wwwroot/js/ui-labels.mjs';
const po=SOURCES.filter(s=>s.code==='PO_UPDATED');
assert.equal(po.length,1);
assert.equal(po[0].label,'PO_IMPORT');
assert.equal(po[0].scope,'FINANCE_SHARED');
assert.equal(po[0].workspace,'Finance');
assert.equal(po[0].family,'po');
assert.equal(apiBase(po[0]),'/api/po');
assert.equal(periodBase(po[0]),'/api/periods');
assert.equal(SOURCES.some(s=>s.code==='PO_IMPORT'),false);
assert.equal(sourceLabel('PO_UPDATED'),'PO_IMPORT');
assert.equal(sourcePath('PO_UPDATED'),'/po-upload.html');
assert.equal(sourcePath('PO_IMPORT'),null);
console.log('PASS: PO_IMPORT presentation, legacy source identity and routes preserved.');
assert.equal(SOURCES.length,15);
assert.equal(new Set(SOURCES.map(s=>s.code)).size,15);
for(const [workspace,count] of [['Finance',6],['Site 1000',5],['Site 6000',4]])assert.equal(SOURCES.filter(s=>s.workspace===workspace).length,count);
for(const s of SOURCES){
  assert.ok(apiBase(s).startsWith('/api/'));assert.ok(periodBase(s).startsWith('/api/'));
  if(s.snapshot){assert.match(validateDate('','2026-02',true),/Snapshot/);continue;}
  assert.equal(validateDate('2026-02-01','2026-02'),'Valid reporting period');
  assert.equal(validateDate('2026-02-28','2026-02'),'Valid reporting period');
  assert.match(validateDate('2026-01-31','2026-02'),/outside/);
  assert.match(validateDate('2026-03-01','2026-02'),/outside/);
  assert.match(validateDate('','2026-02'),/missing/);
  assert.equal(validateDate('2026-02-29','2026-02'),'Invalid date');
}
assert.equal(validateDate('2028-02-29','2028-02'),'Valid reporting period');
assert.equal(validateDate('2027-01-01','2026-12'),'Date is outside the selected reporting period');
console.log('PASS: 15 source descriptors; 14 monthly sources, 1 snapshot; date boundaries, missing dates, leap year and year transition. UI rule preview only, not backend parser tests.');
