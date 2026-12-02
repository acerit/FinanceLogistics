import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {canConfirm,needsPolling,previewCells,templatePresentation,coverageLabel,policyLabel,permittedTradeProfile} from '../../src/FinanceLogistics.Api/wwwroot/js/trade-ui-rules.mjs';
const ready={status:'READY',jobStatus:'SUCCEEDED',periodStatus:'OPEN',errorCount:0,warningCount:1,totalRows:2};
for(const [name,values,ack,stale,expected]of [['warning not accepted',{},false,false,false],['ready reviewed',{},true,false,true],['stale',{},true,true,false],['invalid',{status:'INVALID',errorCount:1},true,false,false],['closed',{periodStatus:'CLOSED'},true,false,false],['failed worker',{jobStatus:'FAILED'},true,false,false],['empty',{totalRows:0},true,false,false],['validating',{status:'VALIDATING'},true,false,false]])test(name,()=>assert.equal(canConfirm({...ready,...values},ack,stale),expected));
test('values preserved',()=>assert.deepEqual(previewCells({normalizedCells:[null,'0','  000123  ']},[]),[null,'0','  000123  ']));
test('control not a transaction',()=>assert.deepEqual(previewCells({rowKind:'PLACEHOLDER',normalizedCells:null},['A']),[null]));
test('invalid visibly unnormalized',()=>assert.deepEqual(previewCells({rowKind:'DATA',normalizedCells:null},['A']),['Not normalized']));
test('Pin cannot deduplicate',()=>assert.match(templatePresentation({profile:'PIN_TEST_1000_WORKBOOK_V1'}).hint,/no deduplication/));
test('Pin no date filter',()=>assert.match(coverageLabel({periodMode:'AS_OF_SNAPSHOT'}),/not filtered/));
test('coverage not business signoff',()=>assert.match(coverageLabel({coverageStart:'2026-01-01',coverageEnd:'2026-12-31'}),/completeness has not been verified/));
test('stop failed polling',()=>assert.equal(needsPolling({status:'VALIDATING',jobStatus:'FAILED'}),false));
test('XLSX only',()=>assert.equal(templatePresentation({profile:'XK_6000_WORKBOOK_V1'}).accept,'.xlsx'));
test('static DOM targets exist',()=>{const js=readFileSync(new URL('../../src/FinanceLogistics.Api/wwwroot/js/trade-upload.mjs',import.meta.url),'utf8');const html=readFileSync(new URL('../../src/FinanceLogistics.Api/wwwroot/trade-upload.html',import.meta.url),'utf8');for(const[,id]of js.matchAll(/\$\('([^']+)'\)/g))assert.ok(html.includes(`id="${id}"`),id);});

test('Pin policy never suggests filtering by date',()=>assert.match(policyLabel({periodMode:'AS_OF_SNAPSHOT'}),/do not filter/));
test('export policy displays its actual date field',()=>assert.match(policyLabel({periodMode:'EXPLICIT_RANGE',coverageProperty:'IssuedDate',coverageStart:'2026-01-01',coverageEndExclusive:'2027-01-01'}),/Issued Date/));

test('R1 export V6 templates are site-specific',()=>{assert.equal(permittedTradeProfile('XK_1000','XK_1000_HEADER1_V6_MONTHLY'),true);assert.equal(permittedTradeProfile('XK_6000','XK_1000_HEADER1_V6_MONTHLY'),false);assert.equal(permittedTradeProfile('XK_6000','XK_6000_HEADER1_V4'),true);assert.equal(permittedTradeProfile('XK_1000','OTHER_EXPORT_1000_HEADER1_V6_MONTHLY'),false);});
test('R1 export displays 31 columns and Created Date',()=>{assert.match(templatePresentation({profile:'XK_1000_HEADER1_V6_MONTHLY'}).hint,/31 columns/);assert.match(policyLabel({periodMode:'SELECTED_MONTH',coverageProperty:'CreatedDate'}),/Created Date/);});

test('R1 Other templates remain separate by site and direction',()=>{for(const kind of ['OTHER_IMPORT','OTHER_EXPORT'])for(const site of ['1000','6000']){const source=`${kind}_${site}`;assert.equal(permittedTradeProfile(source,`${source}_HEADER1_V6_MONTHLY`),true);assert.equal(permittedTradeProfile(source,`${kind}_${site==='1000'?'6000':'1000'}_HEADER1_V6_MONTHLY`),false);assert.equal(permittedTradeProfile(source,`${kind==='OTHER_IMPORT'?'OTHER_EXPORT':'OTHER_IMPORT'}_${site}_HEADER1_V6_MONTHLY`),false);}assert.equal(permittedTradeProfile('PIN_TEST_1000','PIN_TEST_1000_HEADER1_V6_MONTHLY'),false);});
test('R1 Other template hints show the correct business date and width',()=>{assert.match(templatePresentation({profile:'OTHER_IMPORT_1000_HEADER1_V6_MONTHLY'}).hint,/27 columns.*Receipt Date/);assert.match(templatePresentation({profile:'OTHER_EXPORT_6000_HEADER1_V6_MONTHLY'}).hint,/20 columns.*Invoice Date is required/);assert.match(templatePresentation({profile:'OTHER_EXPORT_6000_HEADER1_V6_MONTHLY'}).hint,/Do not substitute Declaration Date/);});

test('R1 Pin V6 snapshot is offered only for site 1000',()=>{assert.equal(permittedTradeProfile('PIN_TEST_1000','PIN_TEST_1000_HEADER1_V6_SNAPSHOT'),true);assert.equal(permittedTradeProfile('PIN_TEST_6000','PIN_TEST_1000_HEADER1_V6_SNAPSHOT'),false);assert.equal(permittedTradeProfile('XK_1000','PIN_TEST_1000_HEADER1_V6_SNAPSHOT'),false);assert.equal(permittedTradeProfile('PIN_TEST_1000','PIN_TEST_1000_HEADER1_V4'),true);});
test('R1 Pin hint describes six-column full snapshot and no filtering',()=>{assert.match(templatePresentation({profile:'PIN_TEST_1000_HEADER1_V6_SNAPSHOT'}).hint,/6 columns.*complete snapshot.*no date filtering or deduplication/);});
