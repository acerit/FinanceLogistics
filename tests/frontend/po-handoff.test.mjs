import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createIdentityClient } from '../../src/FinanceLogistics.Api/wwwroot/js/api-client.mjs';
import { handoffSelection, downloadHandoff, handoffErrorMessage } from '../../src/FinanceLogistics.Api/wwwroot/js/po-handoff-ui.mjs';
const xlsx='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet';
const bytes=new Uint8Array([80,75,3,4,0,255]); // signature fixture, not a full workbook
const blob=()=>new Blob([bytes],{type:xlsx});
function state(site='1000',changes={}) {
  const sourceCode=`NK_${site}`;
  return {sourceCode,periodId:'13',periodCode:'2026-12',requirement:{periodId:'13',requirementId:'91',sourceCode,scopeCode:`SITE_${site}`,periodStatus:'OPEN'},
    policy:{ingestionMode:'SNAPSHOT',periodMode:'SELECTED_MONTH',coverageStart:'2026-12-01',coverageEndExclusive:'2027-01-01'},
    profile:site==='1000'?'NK_1000_HEADER1_44_V7':'NK_6000_HEADER1_31_V5',...changes};
}
const select=()=>handoffSelection(state());
test('handoff site 1000 route and file name',()=>{
  const s=select(); assert.equal(s.path,'/api/logistics/nk/NK_1000/periods/13/po-handoff');
  assert.equal(s.fileName,'Import_1000_2026-12.xlsx'); assert.equal(s.sourceValue,'AGBS');assert.equal(s.width,44);
});
test('handoff site 6000 route and file name',()=>{
  const s=handoffSelection(state('6000'));assert.equal(s.path,'/api/logistics/nk/NK_6000/periods/13/po-handoff');
  assert.equal(s.fileName,'Import_6000_2026-12.xlsx');assert.equal(s.sourceValue,'CSS');assert.equal(s.width,31);
});
test('handoff rejects unknown source and path injection',()=>{
  for(const sourceCode of ['NK_9999','NK_1000/../NK_6000','constructor','__proto__'])assert.equal(handoffSelection(state('1000',{sourceCode})),null);
  for(const periodId of ['0','-1','13?batchId=7','13/../14','2147483648','01',''])assert.equal(handoffSelection(state('1000',{periodId})),null);
});
test('handoff rejects malformed month and year',()=>{
  for(const periodCode of ['2026-13','2026-1','0000-01','9999-12','2026-12/other'])assert.equal(handoffSelection(state('1000',{periodCode})),null);
});
test('handoff requires loaded matching open requirement',()=>{
  const r=state().requirement;
  for(const requirement of [null,{...r,periodId:'14'},{...r,sourceCode:'NK_6000'},{...r,scopeCode:'SITE_6000'},{...r,periodStatus:'CLOSED'}])assert.equal(handoffSelection(state('1000',{requirement})),null);
});
test('handoff requires exact snapshot month policy',()=>{
  const p=state().policy;
  for(const policy of [null,{...p,ingestionMode:'APPEND'},{...p,periodMode:'YEAR_TO_PERIOD'},{...p,coverageStart:'2026-12-02'},{...p,coverageEndExclusive:'2027-01-02'}])assert.equal(handoffSelection(state('1000',{policy})),null);
});
test('handoff only supports current site-specific profiles',()=>{
  for(const profile of ['NK_1000_HEADER1_44_V5','NK_1000_HEADER1_43_V6','NK_6000_HEADER1_31_V5',undefined])assert.equal(handoffSelection(state('1000',{profile})),null);
  assert.equal(handoffSelection(state('6000',{profile:'NK_1000_HEADER1_44_V7'})),null);
});
test('handoff selection key changes with period or requirement or site',()=>{
  const s=select(); assert.notEqual(s.key,handoffSelection(state('6000')).key);
  assert.notEqual(s.key,handoffSelection(state('1000',{requirement:{...state().requirement,requirementId:'92'}})).key);
  assert.notEqual(s.key,handoffSelection(state('1000',{periodId:'14',requirement:{...state().requirement,periodId:'14'}})).key);
});
test('handoff saves only unchanged XLSX bytes with captured site and month',async()=>{
  let calls=0,saves=0; const s=select();
  assert.equal(await downloadHandoff({download:async path=>{calls++;assert.equal(path,s.path);return blob();}},s,()=>true,(b,name)=>{saves++;assert.equal(name,s.fileName);assert.equal(b.type,xlsx);assert.equal(b.size,bytes.length);}),true);
  assert.equal(calls,1);assert.equal(saves,1);
});
test('handoff stale selection blocks before API call',async()=>{
  assert.equal(await downloadHandoff({download:()=>assert.fail('unexpected API request')},select(),()=>false,()=>assert.fail('unexpected save')),false);
});
test('handoff late response after selection changes is discarded',async()=>{
  let current=true;
  assert.equal(await downloadHandoff({download:async()=>{current=false;return blob();}},select(),()=>current,()=>assert.fail('unexpected save')),false);
});
test('handoff checks selection again after asynchronous signature read',async()=>{
  let current=true;const b=blob();b.slice=()=>({arrayBuffer:async()=>{current=false;return bytes.buffer;}});
  assert.equal(await downloadHandoff({download:async()=>b},select(),()=>current,()=>assert.fail('unexpected save')),false);
});
test('handoff rejects HTTP 200 JSON HTML and wrong MIME',async()=>{
  for(const b of [new Blob(['{}'],{type:'application/json'}),new Blob(['<html>'],{type:'text/html'}),new Blob([bytes])])
    await assert.rejects(downloadHandoff({download:async()=>b},select(),()=>true,()=>assert.fail('unexpected save')),/INVALID_HANDOFF_RESPONSE/);
});
test('handoff rejects invalid signature empty or oversized response',async()=>{
  for(const b of [new Blob(['not a ZIP'],{type:xlsx}),new Blob([],{type:xlsx}),new Blob([new Uint8Array(10*1024*1024+1)],{type:xlsx})])
    await assert.rejects(downloadHandoff({download:async()=>b},select(),()=>true,()=>assert.fail('unexpected save')),/INVALID_HANDOFF_RESPONSE/);
});
const now=Date.parse('2026-12-02T03:00:00Z');
const user={userId:'1',roles:['LOGISTICS'],sites:['1000'],permissions:['sources.read']};
const auth={token:'synthetic-token',tokenType:'Bearer',expiresAtUtc:'2026-12-02T04:00:00Z',user};
const json=(data,status=200)=>new Response(JSON.stringify(data),{status,headers:{'Content-Type':'application/json'}});
function client(...responses){const calls=[];const api=createIdentityClient({now:()=>now,fetchImpl:async(path,options)=>{calls.push({path,options});const r=responses.shift();assert.ok(r);return r;}});return {api,calls};}
const session=()=>[json({requestToken:'test-csrf',headerName:'X-CSRF-TOKEN'}),json(auth)];
const binary=()=>new Response(bytes,{headers:{'Content-Type':xlsx}});
test('handoff uses existing bearer authenticated GET and no-store',async()=>{
  const {api,calls}=client(...session(),binary());const s=select();let saved;
  assert.equal(await downloadHandoff(api,s,()=>true,b=>{saved=b;}),true);
  assert.deepEqual(new Uint8Array(await saved.arrayBuffer()),bytes);assert.equal(calls.at(-1).path,s.path);
  assert.equal(calls.at(-1).options.method,'GET');assert.equal(calls.at(-1).options.cache,'no-store');assert.equal(calls.at(-1).options.headers.Authorization,'Bearer synthetic-token');
});
test('handoff API denials never trigger workbook save',async()=>{
  for(const status of [403,404,409,500]){const {api}=client(...session(),json({code:'HANDOFF_PO_UNAVAILABLE',message:'PRIVATE'},status));
    await assert.rejects(downloadHandoff(api,select(),()=>true,()=>assert.fail('unexpected save')),e=>e.status===status);}
});
test('handoff GET retries only after session recovery and blocks changed account',async()=>{
  const {api,calls}=client(...session(),json({code:'SESSION_EXPIRED'},401),json({...auth,user:{...user,userId:'2'}}));
  await assert.rejects(downloadHandoff(api,select(),()=>true,()=>assert.fail('unexpected save')),e=>e.code==='SESSION_CHANGED');
  assert.equal(calls.filter(x=>x.path===select().path).length,1);
});
test('handoff error messages are English and do not reveal server details',()=>{
  for(const status of [401,403,404,409,500])assert.doesNotMatch(handoffErrorMessage({status,message:'PRIVATE CSS invoice'}),/PRIVATE|CSS|invoice/);
  assert.match(handoffErrorMessage({status:409,code:'HANDOFF_DISABLED'}),/not available yet/);
  assert.match(handoffErrorMessage({status:409,code:'HANDOFF_NO_SITE_ROWS'}),/does not complete the submission/);
  assert.match(handoffErrorMessage({message:'INVALID_HANDOFF_RESPONSE'}),/valid XLSX/);
});
test('handoff DOM has independent disabled button and existing controls',()=>{
  const html=readFileSync(new URL('../../src/FinanceLogistics.Api/wwwroot/nk-upload.html',import.meta.url),'utf8');
  const js=readFileSync(new URL('../../src/FinanceLogistics.Api/wwwroot/js/nk-upload.mjs',import.meta.url),'utf8');
  for(const id of ['downloadHandoff','handoffHint','handoffStatus','downloadTemplate','upload','confirm','original'])assert.equal([...html.matchAll(new RegExp(`id="${id}"`,'g'))].length,1);
  assert.match(html,/id="downloadHandoff" disabled/);assert.match(js,/await downloadHandoff\(api,selection,current,saveBlob\)/);
  assert.match(js,/handoffEpoch\+\+; handoffStatus/);assert.match(js,/downloadTemplate.*addEventListener/);
});
