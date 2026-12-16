import assert from 'node:assert/strict';
import {test} from 'node:test';
import {mkdtempSync,readFileSync,writeFileSync,rmSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {pathToFileURL} from 'node:url';
import ts from 'typescript';
const out=mkdtempSync(join(tmpdir(),'po-release-'));
for(const name of ['sources','pilot-rules','pilot-api','po-release']){
 const code=ts.transpileModule(readFileSync(new URL(`../src/${name}.ts`,import.meta.url),'utf8'),{compilerOptions:{target:ts.ScriptTarget.ES2022,module:ts.ModuleKind.ESNext}}).outputText.replaceAll('../../FinanceLogistics.Api/wwwroot/js/upload-crypto.mjs',new URL('../../FinanceLogistics.Api/wwwroot/js/upload-crypto.mjs',import.meta.url).href).replace(/from '([.][/][^']+)'/g,"from '$1.mjs'").replace(/from "([.][/][^"]+)"/g,'from "$1.mjs"');
 writeFileSync(join(out,name+'.mjs'),code);
}
process.on('exit',()=>rmSync(out,{recursive:true,force:true}));
const {SOURCES}=await import(pathToFileURL(join(out,'sources.mjs')).href);
const {canReviewPo,validReview,canRelease,loadPoReview,releasePo,emptyAck}=await import(pathToFileURL(join(out,'po-release.mjs')).href);
function setup(opts={}){
 const source=SOURCES[0],period='2026-01',r={requirementId:'7',periodId:'9',sourceCode:'PO_UPDATED',scopeCode:'FINANCE_SHARED',periodStatus:'OPEN',activeBatchId:null},t={templateVersionId:'8',versionNo:990001,profile:'PO_FINANCE_XLSX_V2_PRODUCT_LINE'},b={batchId:'346',requirementId:'7',profile:t.profile,periodMode:'SELECTED_MONTH',periodStatus:'OPEN',status:'READY',jobStatus:'SUCCEEDED',errorCount:0,totalRows:168,warningCount:168,requirementRowVersion:'AAAAAAAAAAE='};
 const v={batchId:b.batchId,requirementId:r.requirementId,period,firstRelease:true,requiresReason:false,warningCount:168,method:'PO-RAW-LINE-CONTROLS-V1',diagnosticOnly:true,reviewToken:'opaque-token',expiresAtUtc:new Date(Date.now()+600000).toISOString(),warnings:[{code:'NUMERIC_IDENTIFIER',count:168}],impact:[],controls:[]};
 const result={batchId:b.batchId,requirementId:r.requirementId,reviewId:'91',action:'FIRST_RELEASE',sites:[]};
 for(const [siteCode,rows] of [['1000',27],['6000',141]]){
  v.impact.push({siteCode,currentReleaseId:null,currentRows:0,proposedRows:rows,matchedRows:0,removedRows:0,addedRows:rows,requiresRelease:true,currentVersion:0,proposedVersion:1});
  const amount={sum:'123456789012345678901.00001',present:rows,missing:0,negative:0};
  v.controls.push({siteCode,rows,firstTransactionDate:'2026-01-01',lastTransactionDate:'2026-01-31',missingReceiptNumber:0,missingInvoiceNumber:0,distinctReceiptNumberTexts:rows,distinctInvoiceNumberTexts:rows,currencies:[{poCurrency:'USD',rows,invoiceAmount:amount,purchaseFunctionalAmount:amount,invoiceFunctionalAmount:amount}]});
  result.sites.push({siteCode,releaseId:siteCode==='1000'?'101':'102',version:1,sourceBatchId:b.batchId,rows});
 }
 const calls=[];const s={user:{permissions:['sources.confirm']},sources:[source],periods:{PO_UPDATED:[{periodId:'9',periodCode:period,status:'OPEN'}]},client:{async request(path,init){calls.push({path,init});if(init?.method==='POST'){if(opts.fail)throw Error('network');return opts.badResult?{...result,batchId:'999'}:result;}if(path.endsWith('/release-review'))return v;if(path.includes('/history?'))return {items:[{batchId:opts.latest??b.batchId}]};return {...b,...opts.fresh};}}};
 const a={...emptyAck(),periodAndCompleteness:true,controlTotals:true,warningsAndRelease:true,acceptWarnings:true};
 return {source,period,r,t,b,v,result,s,a,calls,args:[s,source,r,t,b,b.batchId,period]};
}
test('eligible only latest READY PO and authorized Finance source',()=>{const x=setup();assert.ok(canReviewPo(...x.args));assert.ok(!canReviewPo(...x.args.slice(0,5),'345',x.period));assert.ok(!canReviewPo(x.s,SOURCES[1],x.r,x.t,x.b,'346',x.period));x.s.user.permissions=[];assert.ok(!canReviewPo(...x.args));});
test('closed/error/job failure and wrong period block review',()=>{for(const change of [{status:'INVALID'},{errorCount:1},{jobStatus:'FAILED'},{periodStatus:'CLOSED'}]){const x=setup();Object.assign(x.b,change);assert.ok(!canReviewPo(...x.args));}const x=setup();assert.ok(!canReviewPo(...x.args.slice(0,6),'2026-02'));});
test('exact server site/control counts and decimal strings validated',()=>{const x=setup();assert.ok(validReview(x.v,x.b,x.period));x.v.controls[0].currencies[0].invoiceAmount.sum=1;assert.ok(!validReview(x.v,x.b,x.period));});
test('wrong batch, period or duplicate site rejected',()=>{for(const mutate of [v=>v.batchId='345',v=>v.period='2026-02',v=>v.impact[1].siteCode='1000',v=>v.impact[0].proposedRows++]){const x=setup();mutate(x.v);assert.ok(!validReview(x.v,x.b,x.period));}});
test('warning count and diagnostic method required',()=>{const x=setup();x.v.warnings[0].count--;assert.ok(!validReview(x.v,x.b,x.period));x.v.warnings[0].count++;x.v.diagnosticOnly=false;assert.ok(!validReview(x.v,x.b,x.period));});
test('expired review and missing acknowledgement block POST',async()=>{const x=setup();await assert.rejects(releasePo(...x.args,x.v,emptyAck()));x.v.expiresAtUtc=new Date(Date.now()-1).toISOString();await assert.rejects(releasePo(...x.args,x.v,x.a));assert.equal(x.calls.length,0);});
test('warning acknowledgement required',()=>{const x=setup();assert.ok(!canRelease(x.v,x.b,x.period,{...x.a,acceptWarnings:false}));});
test('changed revision requires nonempty reason; unchanged version retained',()=>{const x=setup();x.v.firstRelease=false;x.v.requiresReason=true;for(const i of x.v.impact){i.currentReleaseId=i.siteCode==='1000'?'11':'12';i.currentVersion=1;i.currentRows=i.proposedRows;i.matchedRows=i.proposedRows;i.addedRows=0;i.proposedVersion=2;}const i=x.v.impact[1];i.requiresRelease=false;i.proposedVersion=1;assert.ok(validReview(x.v,x.b,x.period));assert.ok(!canRelease(x.v,x.b,x.period,x.a));assert.ok(canRelease(x.v,x.b,x.period,{...x.a,revisionReason:'Corrected PO'}));});
test('review GET uses existing endpoint, no writes',async()=>{const x=setup();assert.equal(await loadPoReview(...x.args),x.v);assert.equal(x.calls.at(-1).path,'/api/po/batches/346/release-review');assert.equal(x.calls.filter(c=>c.init?.method==='POST').length,0);});
test('fresh candidate mismatch or new upload blocks POST',async()=>{for(const opts of [{latest:'347'},{fresh:{requirementRowVersion:'AAAAAAAAAAI='}}]){const x=setup(opts);await assert.rejects(releasePo(...x.args,x.v,x.a));assert.equal(x.calls.filter(c=>c.init?.method==='POST').length,0);}});
test('POST sends opaque token and exact acknowledgements only',async()=>{const x=setup();assert.equal(await releasePo(...x.args,x.v,x.a),x.result);const posts=x.calls.filter(c=>c.init?.method==='POST');assert.equal(posts.length,1);assert.equal(posts[0].path,'/api/po/batches/346/confirm');assert.deepEqual(JSON.parse(posts[0].init.body),{reviewToken:'opaque-token',periodAndCompleteness:true,controlTotals:true,warningsAndRelease:true,acceptWarnings:true,revisionReason:null});});
test('ambiguous POST or wrong response never automatically retried',async()=>{for(const opts of [{fail:true},{badResult:true}]){const x=setup(opts);await assert.rejects(releasePo(...x.args,x.v,x.a));assert.equal(x.calls.filter(c=>c.init?.method==='POST').length,1);}});
