import test from 'node:test';
import assert from 'node:assert/strict';
import {canConfirm,needsPolling,previewCells,templatePresentation,coverageLabel,permittedNkProfile} from '../../src/FinanceLogistics.Api/wwwroot/js/nk-ui-rules.mjs';
const ready={status:'READY',jobStatus:'SUCCEEDED',periodStatus:'OPEN',errorCount:0,warningCount:1,totalRows:2,isCurrent:false};
test('warnings require acknowledgement',()=>assert.equal(canConfirm(ready,false,false),false));
test('reviewed READY can be confirmed',()=>assert.equal(canConfirm(ready,true,false),true));
test('stale preview blocks confirm',()=>assert.equal(canConfirm(ready,true,true),false));
test('INVALID blocks confirm even with acknowledgement',()=>assert.equal(canConfirm({...ready,status:'INVALID',errorCount:1},true,false),false));
test('CLOSED blocks new confirm',()=>assert.equal(canConfirm({...ready,periodStatus:'CLOSED'},true,false),false));
test('invalid raw row is not rendered as zero',()=>assert.deepEqual(previewCells({rowKind:'DATA',normalizedCells:null},['Trx Date','Amount']),['Not normalized','Not normalized']));
test('zero stays zero and null stays null',()=>assert.deepEqual(previewCells({rowKind:'DATA',normalizedCells:['0',null]},['Amount','Invoice']),['0',null]));
test('XLSX only',()=>assert.equal(templatePresentation({profile:'NK_1000_WORKBOOK_V1',versionNo:950001}).accept,'.xlsx'));
test('QUEUED worker polls',()=>assert.equal(needsPolling({status:'RECEIVED',jobStatus:'QUEUED'}),true));
test('coverage label does not assert completeness',()=>assert.match(coverageLabel({coverageStart:'2026-01-01',coverageEnd:'2026-08-28',periodMode:'EXPLICIT_RANGE'}),/does not establish completeness/));

test('R1 NK profile options are site-specific and old upload contracts remain available',()=>{
  assert.equal(permittedNkProfile('NK_1000','NK_1000_HEADER1_44_V7'),true);
  assert.equal(permittedNkProfile('NK_1000','NK_1000_HEADER1_43_V6'),true);
  assert.equal(permittedNkProfile('NK_1000','NK_1000_HEADER1_44_V5'),true);
  assert.equal(permittedNkProfile('NK_6000','NK_6000_HEADER1_31_V5'),true);
  assert.equal(permittedNkProfile('NK_6000','NK_6000_HEADER1_V4'),true);
  assert.equal(permittedNkProfile('NK_6000','NK_1000_HEADER1_44_V7'),false);
  assert.equal(permittedNkProfile('NK_1000','NK_6000_HEADER1_31_V5'),false);
  assert.equal(permittedNkProfile('UNKNOWN','NK_6000_HEADER1_V4'),false);
});
test('R1 NK template hints reflect correct site layout and optional Product Line',()=>{
  assert.match(templatePresentation({profile:'NK_1000_HEADER1_44_V7'}).hint,/44 columns/);
  assert.match(templatePresentation({profile:'NK_1000_HEADER1_44_V7'}).hint,/Has EEC/);
  assert.match(templatePresentation({profile:'NK_6000_HEADER1_31_V5'}).hint,/31 columns/);
  assert.match(templatePresentation({profile:'NK_6000_HEADER1_31_V5'}).hint,/no Has EEC/);
});
