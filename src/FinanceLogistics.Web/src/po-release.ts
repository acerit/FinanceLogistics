import type {Batch, LiveSession, Requirement, Template} from './live';
import type {Source} from './sources';
import {currentTemplate, validId} from './pilot-rules';
import {getBatch} from './pilot-api';

export type Impact={siteCode:string;currentReleaseId:string|null;currentRows:number;proposedRows:number;matchedRows:number;removedRows:number;addedRows:number;requiresRelease:boolean;currentVersion:number;proposedVersion:number};
export type Amount={sum:string|null;present:number;missing:number;negative:number};
export type Currency={poCurrency:string|null;rows:number;invoiceAmount:Amount;purchaseFunctionalAmount:Amount;invoiceFunctionalAmount:Amount};
export type SiteControl={siteCode:string;rows:number;firstTransactionDate:string|null;lastTransactionDate:string|null;missingReceiptNumber:number;missingInvoiceNumber:number;distinctReceiptNumberTexts:number;distinctInvoiceNumberTexts:number;currencies:Currency[]};
export type ReleaseReview={batchId:string;requirementId:string;period:string;firstRelease:boolean;requiresReason:boolean;legacyBootstrap?:boolean;warningCount:number;impact:Impact[];controls:SiteControl[];warnings:{code:string;count:number}[];method:string;diagnosticOnly:boolean;reviewToken:string;expiresAtUtc:string};
export type ReleaseAck={periodAndCompleteness:boolean;controlTotals:boolean;warningsAndRelease:boolean;acceptWarnings:boolean;revisionReason:string};
export const emptyAck=():ReleaseAck=>({periodAndCompleteness:false,controlTotals:false,warningsAndRelease:false,acceptWarnings:false,revisionReason:''});
export type ReleaseResult={batchId:string;requirementId:string;reviewId:string;action:string;sites:{siteCode:string;releaseId:string;version:number;sourceBatchId:string;rows:number}[]};
const count=(v:unknown):v is number=>typeof v==='number'&&Number.isSafeInteger(v)&&v>=0;
const siteCodes=['1000','6000'];
const exactSites=(a:{siteCode:string}[])=>Array.isArray(a)&&a.length===2&&siteCodes.every(s=>a.filter(x=>x?.siteCode===s).length===1);
export function canReviewPo(s:LiveSession,source:Source,r:Requirement,t:Template,b:Batch,latest:string|undefined,period:string){
 return source.code==='PO_UPDATED'&&source.family==='po'&&source.scope==='FINANCE_SHARED'&&s.user.permissions.includes('sources.confirm')&&s.sources.some(x=>x.code===source.code&&x.scope===source.scope)&&validId(r.requirementId)&&validId(b.batchId)&&r.sourceCode===source.code&&r.scopeCode===source.scope&&r.periodStatus==='OPEN'&&r.activeBatchId!==b.batchId&&s.periods[source.code]?.some(p=>p.periodId===r.periodId&&p.periodCode===period&&p.status==='OPEN')===true&&currentTemplate(source,t)&&t.versionNo===990001&&b.requirementId===r.requirementId&&b.batchId===latest&&b.profile===t.profile&&b.periodMode==='SELECTED_MONTH'&&b.periodStatus==='OPEN'&&b.status==='READY'&&b.jobStatus==='SUCCEEDED'&&b.errorCount===0&&count(b.totalRows)&&b.totalRows>0&&count(b.warningCount);
}
const amountValid=(a:Amount,rows:number)=>!!a&&count(a.present)&&count(a.missing)&&count(a.negative)&&a.present+a.missing===rows&&a.negative<=a.present&&(a.present===0?a.sum===null:typeof a.sum==='string'&&/^-?\d+(\.\d+)?$/.test(a.sum));
export function validReview(v:ReleaseReview,b:Batch,period:string,now=Date.now()):boolean {
 if(!v||v.batchId!==b.batchId||v.requirementId!==b.requirementId||v.period!==period||v.warningCount!==b.warningCount||v.method!=='PO-RAW-LINE-CONTROLS-V1'||v.diagnosticOnly!==true||typeof v.firstRelease!=='boolean'||typeof v.requiresReason!=='boolean'||typeof v.reviewToken!=='string'||!v.reviewToken||v.reviewToken.length>8192||typeof v.expiresAtUtc!=='string'||!Number.isFinite(Date.parse(v.expiresAtUtc))||Date.parse(v.expiresAtUtc)<=now||!exactSites(v.impact)||!exactSites(v.controls)||!Array.isArray(v.warnings))return false;
 if(v.warnings.some(w=>!w||typeof w.code!=='string'||!w.code||!count(w.count)||w.count===0)||new Set(v.warnings.map(w=>w.code)).size!==v.warnings.length||v.warnings.reduce((n,w)=>n+w.count,0)!==b.warningCount)return false;
 if(v.impact.some(x=>![x.currentRows,x.proposedRows,x.matchedRows,x.removedRows,x.addedRows,x.currentVersion,x.proposedVersion].every(count)||x.matchedRows+x.removedRows!==x.currentRows||x.matchedRows+x.addedRows!==x.proposedRows||typeof x.requiresRelease!=='boolean'||x.proposedVersion!==x.currentVersion+(x.requiresRelease?1:0)||(v.firstRelease?(x.currentReleaseId!==null||x.currentVersion!==0||!x.requiresRelease):(!validId(x.currentReleaseId)||x.currentVersion<1))))return false;
 if((v.legacyBootstrap===true&&!v.firstRelease)||v.requiresReason!==((v.legacyBootstrap===true||!v.firstRelease)&&v.impact.some(x=>x.requiresRelease))||v.impact.reduce((n,x)=>n+x.proposedRows,0)!==b.totalRows)return false;
 return v.controls.every(c=>count(c.rows)&&c.rows===v.impact.find(x=>x.siteCode===c.siteCode)?.proposedRows&&[c.missingReceiptNumber,c.missingInvoiceNumber,c.distinctReceiptNumberTexts,c.distinctInvoiceNumberTexts].every(n=>count(n)&&n<=c.rows)&&Array.isArray(c.currencies)&&c.currencies.reduce((n,g)=>n+g.rows,0)===c.rows&&c.currencies.every(g=>!!g&&count(g.rows)&&g.rows>0&&(g.poCurrency===null||typeof g.poCurrency==='string')&&[g.invoiceAmount,g.purchaseFunctionalAmount,g.invoiceFunctionalAmount].every(a=>amountValid(a,g.rows))));
}
export function canRelease(v:ReleaseReview,b:Batch,period:string,a:ReleaseAck,now=Date.now()){
 return validReview(v,b,period,now)&&a.periodAndCompleteness&&a.controlTotals&&a.warningsAndRelease&&(v.warningCount===0||a.acceptWarnings)&&(!v.requiresReason||a.revisionReason.trim().length>0)&&a.revisionReason.trim().length<=1000&&!/[\x00-\x1f\x7f-\x9f]/.test(a.revisionReason.trim());
}
async function verifyCandidate(s:LiveSession,source:Source,r:Requirement,t:Template,b:Batch,latest:string|undefined,period:string){
 if(!canReviewPo(s,source,r,t,b,latest,period))throw Error('PO release unavailable. Refresh history and review.');
 const fresh=await getBatch(s,source,r,b.batchId);
 const history=await s.client.request<{items:{batchId:string}[] }>(`/api/po/requirements/${r.requirementId}/history?page=1`);
 if(history.items?.[0]?.batchId!==b.batchId||!canReviewPo(s,source,r,t,fresh,latest,period)||fresh.requirementRowVersion!==b.requirementRowVersion||fresh.totalRows!==b.totalRows||fresh.warningCount!==b.warningCount)throw Error('PO candidate changed. Review the latest version.');
}
export async function loadPoReview(s:LiveSession,source:Source,r:Requirement,t:Template,b:Batch,latest:string|undefined,period:string){
 await verifyCandidate(s,source,r,t,b,latest,period);
 const v=await s.client.request<ReleaseReview>(`/api/po/batches/${b.batchId}/release-review`);
 if(!validReview(v,b,period))throw Error('Release review response could not be verified.');
 return v;
}
export async function releasePo(s:LiveSession,source:Source,r:Requirement,t:Template,b:Batch,latest:string|undefined,period:string,v:ReleaseReview,a:ReleaseAck){
 if(!canRelease(v,b,period,a))throw Error('Review expired or acknowledgement incomplete. Review again.');
 await verifyCandidate(s,source,r,t,b,latest,period);
 if(!canRelease(v,b,period,a))throw Error('Review expired. Review again.');
 const result=await s.client.request<ReleaseResult>(`/api/po/batches/${b.batchId}/confirm`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({reviewToken:v.reviewToken,periodAndCompleteness:a.periodAndCompleteness,controlTotals:a.controlTotals,warningsAndRelease:a.warningsAndRelease,acceptWarnings:a.acceptWarnings,revisionReason:v.requiresReason?a.revisionReason.trim():null})});
 const expectedAction=v.legacyBootstrap===true?'LEGACY_BOOTSTRAP':v.firstRelease?'FIRST_RELEASE':v.requiresReason?'REVISION':'NO_CHANGE';
 if(!result||result.batchId!==b.batchId||result.requirementId!==r.requirementId||!validId(result.reviewId)||result.action!==expectedAction||!exactSites(result.sites)||result.sites.some(x=>{const i=v.impact.find(y=>y.siteCode===x.siteCode)!;return !validId(x.releaseId)||!validId(x.sourceBatchId)||x.version!==i.proposedVersion||x.rows!==i.proposedRows||(i.requiresRelease?x.sourceBatchId!==b.batchId:x.releaseId!==i.currentReleaseId);}))throw Error('Release response could not be verified. Check History before retry.');
 return result;
}
