import assert from 'node:assert/strict';
import {test} from 'node:test';
import {mkdtempSync,readFileSync,writeFileSync,rmSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {pathToFileURL} from 'node:url';
import ts from 'typescript';
const out=mkdtempSync(join(tmpdir(),'export-handoff-'));
for(const name of ['sources','export-handoff','upload-ux','finance-handoff']){
 const code=ts.transpileModule(readFileSync(new URL(`../src/${name}.ts`,import.meta.url),'utf8'),{compilerOptions:{target:ts.ScriptTarget.ES2022,module:ts.ModuleKind.ESNext}}).outputText.replace(/from '([^']+)'/g,"from '$1.mjs'").replace(/from "([^"]+)"/g,'from "$1.mjs"');
 writeFileSync(join(out,name+'.mjs'),code);
}
process.on('exit',()=>rmSync(out,{recursive:true,force:true}));
const {SOURCES}=await import(pathToFileURL(join(out,'sources.mjs')).href);
const {exportPath,exportStatus,releaseExport,downloadExport}=await import(pathToFileURL(join(out,'export-handoff.mjs')).href);
function setup(code,result={state:'RELEASED',activeBatchId:'10419'}){const source=SOURCES.find(s=>s.code===code),calls=[];const session={sources:[source],periods:{[code]:[{periodCode:'2026-04',periodId:'51'}]},user:{permissions:['sources.confirm']},client:{request:async(path,options)=>{calls.push({path,options});return result;}}};return {source,session,calls};}
test('Finance release and site download routes are distinct from import',()=>{for(const [code,path] of [['PO_EXPORT','/api/finance/PO_EXPORT/periods/51/export-release'],['XK_1000','/api/logistics/trade/XK_1000/periods/51/export-handoff'],['XK_6000','/api/logistics/trade/XK_6000/periods/51/export-handoff']]){const a=setup(code);assert.equal(exportPath(a.session,a.source,'2026-04'),path);}});
test('unassigned site, missing period and unrelated sources fail closed',()=>{const a=setup('XK_1000');assert.throws(()=>exportPath(a.session,SOURCES.find(x=>x.code==='XK_6000'),'2026-04'));assert.throws(()=>exportPath(a.session,a.source,'2026-05'));const b=setup('NK_1000');assert.throws(()=>exportPath(b.session,b.source,'2026-04'));});
test('site status is advisory and only queries its assigned route',async()=>{const a=setup('XK_1000',{state:'NO_SITE_ROWS'});assert.equal((await exportStatus(a.session,a.source,'2026-04')).state,'NO_SITE_ROWS');assert.match(a.calls[0].path,/XK_1000\/periods\/51\/export-handoff\/status$/);});
test('release sends explicit current batch and reason exactly once',async()=>{const a=setup('PO_EXPORT');await releaseExport(a.session,a.source,'2026-04','10419','test reason');assert.equal(a.calls.length,1);assert.deepEqual(JSON.parse(a.calls[0].options.body),{expectedBatchId:'10419',reason:'test reason'});});
test('wrong response batch does not retry and Logistics cannot release',async()=>{const a=setup('PO_EXPORT',{state:'RELEASED',activeBatchId:'999'});await assert.rejects(releaseExport(a.session,a.source,'2026-04','10419',''));assert.equal(a.calls.length,1);const b=setup('XK_1000');await assert.rejects(releaseExport(b.session,b.source,'2026-04','10419',''));assert.equal(b.calls.length,0);});
test('Finance cannot use site download helper',async()=>{const a=setup('PO_EXPORT');await assert.rejects(downloadExport(a.session,a.source,'2026-04'));});

const {siteReleaseGate,readSiteHandoff}=await import(pathToFileURL(join(out,'finance-handoff.mjs')).href);
test('Import and Export fail closed until the correct site release is verified',()=>{
 for(const code of ['NK_1000','NK_6000','XK_1000','XK_6000']){
  const {source}=setup(code);
  for(const state of [null,'NOT_RELEASED','UNAVAILABLE','NO_SITE_ROWS'])assert.deepEqual(siteReleaseGate(source,state),{managed:true,download:false,submission:false});
  assert.deepEqual(siteReleaseGate(source,'RELEASED'),{managed:true,download:true,submission:true});
 }
 for(const code of ['PO_EXPORT','PO_UPDATED','OTHER_IMPORT_1000','OTHER_EXPORT_6000','PIN_TEST_1000'])assert.deepEqual(siteReleaseGate(setup(code).source,null),{managed:false,download:false,submission:true});
});
test('Import status must match authorized site and period; no cross-site request',async()=>{
 const a=setup('NK_1000',{state:'RELEASED',periodId:'51',sourceCode:'NK_1000'});
 assert.equal(await readSiteHandoff(a.session,a.source,'2026-04'),'RELEASED');
 assert.equal(a.calls[0].path,'/api/logistics/nk/NK_1000/periods/51/po-handoff/status');
 assert.equal(await readSiteHandoff(a.session,setup('NK_6000').source,'2026-04'),'UNAVAILABLE');assert.equal(a.calls.length,1);
 const wrong=setup('NK_1000',{state:'RELEASED',periodId:'50',sourceCode:'NK_1000'});assert.equal(await readSiteHandoff(wrong.session,wrong.source,'2026-04'),'UNAVAILABLE');
});
test('Export requires a released site before loading the submission form',async()=>{
 const a=setup('XK_1000',{state:'DISABLED'});assert.equal(await readSiteHandoff(a.session,a.source,'2026-04'),'UNAVAILABLE');
 const b=setup('XK_6000',{state:'RELEASED'});assert.equal(await readSiteHandoff(b.session,b.source,'2026-04'),'RELEASED');assert.equal(siteReleaseGate(b.source,'RELEASED').submission,true);
});

const {readImportHandoffInfo,releaseTotal,releaseLabel}=await import(pathToFileURL(join(out,'finance-handoff.mjs')).href);
test('Import summary uses only the verified site count',async()=>{
 const a=setup('NK_1000',{state:'RELEASED',periodId:'51',sourceCode:'NK_1000',rowCount:18});
 assert.deepEqual(await readImportHandoffInfo(a.session,a.source,'2026-04'),{state:'RELEASED',rowCount:18});
 const b=setup('NK_1000',{state:'RELEASED',periodId:'50',sourceCode:'NK_1000',rowCount:999});
 assert.deepEqual(await readImportHandoffInfo(b.session,b.source,'2026-04'),{state:'UNAVAILABLE',rowCount:null});
 const c=setup('NK_1000',{state:'NO_SITE_ROWS',periodId:'51',sourceCode:'NK_1000',rowCount:0});
 assert.deepEqual(await readImportHandoffInfo(c.session,c.source,'2026-04'),{state:'NO_SITE_ROWS',rowCount:0});
});
test('unknown and inconsistent counts never display a fabricated total',async()=>{
 assert.equal(releaseTotal(1,31),32);assert.equal(releaseTotal(0,0),0);assert.equal(releaseTotal(null,31),null);assert.equal(releaseTotal(-1,1),null);
 const a=setup('NK_1000',{state:'NOT_RELEASED',periodId:'51',sourceCode:'NK_1000',rowCount:17});
 assert.deepEqual(await readImportHandoffInfo(a.session,a.source,'2026-04'),{state:'NOT_RELEASED',rowCount:null});
 assert.equal(releaseLabel('READY_TO_RELEASE'),'Ready to release');assert.equal(releaseLabel('NO_SITE_ROWS'),'No data for this site');
});
