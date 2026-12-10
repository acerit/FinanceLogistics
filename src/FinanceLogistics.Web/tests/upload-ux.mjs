import assert from 'node:assert/strict';
import {test} from 'node:test';
import {readFileSync} from 'node:fs';
import ts from 'typescript';
const js=ts.transpileModule(readFileSync(new URL('../src/upload-ux.ts',import.meta.url),'utf8'),{compilerOptions:{target:ts.ScriptTarget.ES2022,module:ts.ModuleKind.ESNext}}).outputText;
const {localMonth,validMonth,periodYears,monthOptions,severity,issueColumn,rowIssues,previewColumns,collectIssues,excelColumn,isBackdrop,dismissPrompt,pilotTemplate,readWithDeadline,validationWaitMessage,parseHandoffStatus,historyTime,validationOutcome,requiresPoHandoff,orderedIssues,issuePage,templateFileName,trackingCsv,poMissingCells,poMissingTracking}=await import('data:text/javascript;base64,'+Buffer.from(js).toString('base64'));
const row={sheetName:'PO update',recordNumber:3,rawCells:[{ordinal:1,header:'Source',text:'AGBS'},{ordinal:3,header:'Trx date',text:'2026-11-30'},{ordinal:4,header:'PO Num',text:'00001'}]};
const issue={sheetName:'PO update',recordNumber:3,columnName:'Trx Date',severity:'ERROR',issueCode:'WRONG_PERIOD',message:'Date outside month'};
test('period default follows local month',()=>assert.equal(localMonth(new Date(2027,0,1)), '2027-01'));
test('year choices include next year and historic configured year',()=>assert.deepEqual(periodYears([{periodCode:'2025-01'}],'2026-12',new Date(2026,11,3)),[2027,2026,2025]));
test('12 months, configured status and missing year remain distinct',()=>{const p=monthOptions(2027,[{periodCode:'2027-01',status:'OPEN'},{periodCode:'2027-02',status:'CLOSED'}]);assert.equal(p.length,12);assert.deepEqual(p.slice(0,3).map(x=>x.status),['Open','CLOSED','Not configured']);assert.equal(p[11].code,'2027-12');});
test('invalid months rejected',()=>{for(const p of ['2027-00','2027-13','2027-1','2027-01-01'])assert.equal(validMonth(p),false);});
test('mixed period status is not open',()=>assert.equal(monthOptions(2027,[{periodCode:'2027-01',status:'OPEN'},{periodCode:'2027-01',status:'CLOSED'}])[0].status,'Mixed status'));
test('wrong period maps to actual header without mutating raw values',()=>{assert.equal(issueColumn(issue,row),3);assert.equal(row.rawCells[1].text,'2026-11-30');});
test('exact sheet and row required',()=>{assert.equal(issueColumn({...issue,sheetName:'Other'},row),null);assert.equal(issueColumn({...issue,recordNumber:4},row),null);assert.equal(issueColumn({...issue,sheetName:null},row),null);});
test('missing required cell shown at authoritative address',()=>{const i={...issue,columnName:'Receipt Num',message:'B3: Required value missing'};assert.equal(issueColumn(i,row),2);assert.deepEqual(previewColumns([row],[i]),[1,2,3,4]);});
test('ambiguous repeated header does not guess',()=>assert.equal(issueColumn(issue,{...row,rawCells:[...row.rawCells,{ordinal:8,header:'Trx Date',text:'2026-12-01'}]}),null));
test('address and header conflict is not mapped',()=>assert.equal(issueColumn({...issue,message:'A3: Outside period'},row),null));
test('row issue does not highlight arbitrary cell',()=>assert.equal(issueColumn({...issue,columnName:null,message:'Duplicate row'},row),null));
test('severity precedence and info distinction',()=>{assert.equal(severity([{severity:'WARNING'},issue]),'error');assert.equal(severity([{severity:'INFO'}]),'');assert.equal(severity([{severity:'WARNING'}]),'warning');});
test('row issue collection excludes foreign sheets and informational issues',()=>assert.equal(rowIssues(row,[issue,{...issue,sheetName:'Other'},{...issue,severity:'INFO'}]).length,1));
test('excel column labels',()=>assert.deepEqual([1,26,27,44,16384].map(excelColumn),['A','Z','AA','AR','XFD']));
test('all issue pages fetched, not just first page',async()=>{const r=await collectIssues(async page=>({page,pageSize:2,total:3,items:page===1?[issue,issue]:[issue]}));assert.equal(r.items.length,3);assert.equal(r.complete,true);});
test('issue cap is visibly incomplete',async()=>{const r=await collectIssues(async page=>({page,pageSize:1,total:3,items:[issue]}),()=>true,2);assert.equal(r.complete,false);assert.equal(r.total,3);assert.equal(r.items.length,2);});
test('changed pagination total blocked',async()=>await assert.rejects(collectIssues(async page=>({page,pageSize:1,total:page===1?3:4,items:[issue]}))));
test('missing page blocked',async()=>await assert.rejects(collectIssues(async page=>({page,pageSize:2,total:3,items:[issue]}))));
test('stale selection cancels issue collection',async()=>await assert.rejects(collectIssues(async page=>({page,pageSize:1,total:1,items:[issue]}),()=>false)));
test('empty issue list allowed',async()=>assert.deepEqual(await collectIssues(async page=>({page,pageSize:50,total:0,items:[]})),{items:[],total:0,complete:true}));

test('backdrop closes but clicks inside do not',()=>{const overlay={},inside={};assert.equal(isBackdrop(overlay,overlay),true);assert.equal(isBackdrop(inside,overlay),false);});
test('dismiss unsent file requires confirmation',()=>{assert.match(dismissPrompt(false,true),/clear the selected local file/);assert.equal(dismissPrompt(false,false),'');});
test('dismiss pending upload warns to check history',()=>{assert.match(dismissPrompt(true,true),/Check history/);});
test('pilot template only selects approved test version after exact profile match',()=>{const templates=[{versionNo:990002,profile:'P'},{versionNo:990001,profile:'P'},{versionNo:990001,profile:'Q'}];assert.deepEqual(pilotTemplate(templates,t=>t.profile==='P'),[templates[1]]);});

test('deadline read returns completed value',async()=>assert.equal(await readWithDeadline(async()=>33,100),33));
test('deadline read propagates failure',async()=>await assert.rejects(readWithDeadline(async()=>{throw Error('SQL unavailable')},100),/SQL unavailable/));
test('deadline read releases a stalled status request',async()=>await assert.rejects(readWithDeadline(()=>new Promise(()=>{}),5),/timed out/));
test('late read result does not change timeout outcome',async()=>{let finish;const work=readWithDeadline(()=>new Promise(r=>{finish=r}),5);await assert.rejects(work,/timed out/);finish(33);});
test('paused validation explicitly warns not to upload another version',()=>assert.match(validationWaitMessage,/do not upload another version/));

test('site release status fails closed on wrong context',()=>{assert.equal(parseHandoffStatus({state:'RELEASED',periodId:'49',sourceCode:'NK_6000'},'49','NK_1000'),'UNAVAILABLE');assert.equal(parseHandoffStatus({state:'RELEASED',periodId:'48',sourceCode:'NK_6000'},'49','NK_6000'),'UNAVAILABLE');});
test('site release distinguishes unreleased and zero rows',()=>{for(const state of ['RELEASED','NOT_RELEASED','NO_SITE_ROWS'])assert.equal(parseHandoffStatus({state,periodId:'49',sourceCode:'NK_6000'},'49','NK_6000'),state);});
test('history displays Vietnam time and invalid dates safely',()=>{assert.match(historyTime('2026-02-01T01:00:00Z'),/08:00:00/);assert.equal(historyTime('bad'),'Unavailable');});
test('received and pending uploads are not reported successful',()=>assert.equal(validationOutcome({status:'RECEIVED',jobStatus:'QUEUED',totalRows:0,errorCount:0,warningCount:0}),null));
test('ready, invalid and failed validation have distinct outcomes',()=>{const b={status:'READY',jobStatus:'SUCCEEDED',totalRows:33,errorCount:0,warningCount:1};assert.equal(validationOutcome(b).kind,'success');assert.equal(validationOutcome({...b,status:'INVALID',errorCount:2}).kind,'error');assert.equal(validationOutcome({...b,jobStatus:'FAILED'}).kind,'error');});

test('only NK sources require PO handoff',()=>{assert.equal(requiresPoHandoff('nk'),true);for(const family of ['po','finance','trade'])assert.equal(requiresPoHandoff(family),false);});
test('errors first across fetched pages and exact severity filtering',()=>{const warning={...issue,severity:'WARNING'},info={...issue,severity:'INFO'};assert.deepEqual(orderedIssues([warning,info,issue]).map(i=>i.severity),['ERROR','WARNING','INFO']);assert.deepEqual(orderedIssues([warning,issue],'error'),[issue]);assert.deepEqual(orderedIssues([warning,issue],'warning'),[warning]);});
test('issue paging filters before pagination',()=>{const warnings=Array.from({length:100},()=>({...issue,severity:'WARNING'}));const p=issuePage([...warnings,issue],'error',3);assert.equal(p.total,1);assert.equal(p.page,1);assert.deepEqual(p.items,[issue]);});
test('template filename uses selected period and site',()=>{assert.equal(templateFileName('Other Export','Site 6000','2026-12'),'Other_Export_Site_6000_2026-12.xlsx');assert.equal(templateFileName('Supplier Payment Register','Finance','2026-01'),'Supplier_Payment_Register_2026-01.xlsx');assert.throws(()=>templateFileName('Import','Site 1000','2026-13'));});
test('tracking CSV quotes user content and blocks formula injection',()=>{const csv=trackingCsv([{...issue,message:'=1+1',columnName:'a"b'}]);assert.ok(csv.includes("'=1+1"));assert.ok(csv.includes('"a""b"'));assert.ok(csv.includes('Excel row'));});

test('PO missing tracking includes actionable blank cells, not optional Product Line',()=>{const r={...row,rawCells:[{ordinal:14,header:'Invoice No.',text:null},{ordinal:16,header:'Invoice Amount',text:'0'},{ordinal:18,header:'Product Line',text:''}]};assert.deepEqual(poMissingCells(r).map(x=>x.ordinal),[14]);assert.equal(poMissingTracking(r)[0].message.startsWith('N3:'),true);assert.equal(poMissingTracking(r)[0].severity,'CHECK');});
