import type {Period,Row,Issue,Page} from './live';
export const validMonth=(p:string)=>/^20\d{2}-(0[1-9]|1[0-2])$/.test(p);
export function localMonth(now=new Date()){return `${now.getFullYear()}-${String(now.getMonth()+1).padStart(2,'0')}`;}
export function periodYears(periods:Period[],selected:string,now=new Date()){
 return [...new Set([now.getFullYear(),now.getFullYear()+1,...periods.filter(p=>validMonth(p.periodCode)).map(p=>Number(p.periodCode.slice(0,4))),...(validMonth(selected)?[Number(selected.slice(0,4))]:[])])].filter(y=>y>=2000&&y<=2099).sort((a,b)=>b-a);
}
export function monthOptions(year:number,periods:Period[]){return Array.from({length:12},(_,i)=>{const code=`${year}-${String(i+1).padStart(2,'0')}`,matches=periods.filter(p=>p.periodCode===code);return {code,status:!matches.length?'Not configured':matches.every(p=>p.status==='OPEN')?'Open':matches.some(p=>p.status==='OPEN')?'Mixed status':matches.map(p=>p.status).filter((x,i,a)=>a.indexOf(x)===i).join(' / ')};});}
export const severity=(issues:Issue[])=>issues.some(i=>i.severity==='ERROR')?'error':issues.some(i=>i.severity==='WARNING')?'warning':'';
export const excelColumn=(n:number)=>{let s='';while(n>0){n--;s=String.fromCharCode(65+n%26)+s;n=Math.floor(n/26);}return s;};
const norm=(s:string)=>s.normalize('NFC').trim().replace(/\s+/g,' ').toLowerCase();
const sameRow=(i:Issue,r:Row)=>i.recordNumber===r.recordNumber&&!!i.sheetName&&i.sheetName===r.sheetName;
// Only an unambiguous header or an explicit server-supplied address at the start of the message.
// No guessed column for row-level issues, no match across worksheets.
export function issueColumn(i:Issue,r:Row):number|null{
 if(!sameRow(i,r)||!severity([i]))return null;
 const h=i.columnName?norm(i.columnName):'', matches=h?r.rawCells.filter(c=>norm(c.header)===h):[];
 const address=/^([A-Z]{1,3})([1-9]\d*):\s/.exec(i.message);
 if(address&&Number(address[2])===r.recordNumber){
  let n=0;for(const c of address[1])n=n*26+c.charCodeAt(0)-64;
  if(n<1||n>16384||matches.length&& !matches.some(c=>c.ordinal===n))return null;
  const raw=r.rawCells.find(c=>c.ordinal===n);
  if(h&&raw&&norm(raw.header)!==h)return null;
  // Missing raw cells are possible for REQUIRED. Address is from authoritative parser.
  return n;
 }
 return matches.length===1?matches[0].ordinal:null;
}
export function rowIssues(r:Row,issues:Issue[]){return issues.filter(i=>sameRow(i,r)&&!!severity([i]));}
export function previewColumns(rows:Row[],issues:Issue[]){const cols=new Set<number>();for(const r of rows){for(const c of r.rawCells)cols.add(c.ordinal);for(const i of rowIssues(r,issues)){const n=issueColumn(i,r);if(n!==null)cols.add(n);}}return [...cols].sort((a,b)=>a-b);}
export async function collectIssues<T>(read:(page:number)=>Promise<Page<T>>,active:()=>boolean=()=>true,limit=200){
 const items:T[]=[];let expected:number|undefined, size:number|undefined;
 for(let page=1;page<=limit;page++){
  if(!active())throw Error('Preview changed.');
  const p=await read(page);
  if(!active())throw Error('Preview changed.');
  if(p.page!==page||!Number.isInteger(p.pageSize)||p.pageSize<=0||!Number.isInteger(p.total)||p.total<0||!Array.isArray(p.items)||p.items.length>p.pageSize||(expected!==undefined&&(p.total!==expected||p.pageSize!==size)))throw Error('Issue list changed. Refresh the batch.');
  expected=p.total;size=p.pageSize;
  if(p.items.length!==Math.min(size,Math.max(0,expected-(page-1)*size)))throw Error('Incomplete issue response. Refresh the batch.');
  items.push(...p.items);
  if(items.length===expected)return {items,total:expected,complete:true};
 }
 return {items,total:expected??0,complete:false};
}

// Only backdrop clicks close the panel. Local dismissal never changes persisted batches.
export const isBackdrop=(target:unknown,current:unknown)=>target===current;
export function dismissPrompt(posting:boolean,hasFile:boolean){return posting?'An upload request may still finish on the server. Close this panel? Check history before uploading again.':hasFile?'Close this panel and clear the selected local file? Previously uploaded versions are kept.':'';}
export function pilotTemplate<T extends {versionNo:number}>(templates:T[],matches:(t:T)=>boolean,version=990001){return templates.filter(t=>t.versionNo===version&&matches(t));}

// Time-limit reads only. A late response cannot update a caller that has already timed out.
// Never apply this wrapper to upload or confirmation: timeout cannot establish write outcome.
export async function readWithDeadline<T>(read:()=>Promise<T>,ms=15000):Promise<T>{
 let timer:ReturnType<typeof setTimeout>|undefined;
 try{return await Promise.race([Promise.resolve().then(read),new Promise<never>((_,reject)=>{timer=setTimeout(()=>reject(Error('Status/read request timed out. Refresh status or History.')),ms);})]);}
 finally{if(timer!==undefined)clearTimeout(timer);}
}
export const validationWaitMessage='Validation result is not available yet. The job may still be running. Refresh status or check History; do not upload another version.';


export type HandoffState = 'RELEASED'|'NO_SITE_ROWS'|'NOT_RELEASED'|'UNAVAILABLE';
export function parseHandoffStatus(value:unknown,periodId:string,sourceCode:string):HandoffState {
 const v=value as {state?:unknown;periodId?:unknown;sourceCode?:unknown}|null;
 if(!v||v.periodId!==periodId||v.sourceCode!==sourceCode)return 'UNAVAILABLE';
 return v.state==='RELEASED'||v.state==='NO_SITE_ROWS'||v.state==='NOT_RELEASED'?v.state:'UNAVAILABLE';
}
export function historyTime(value:string):string {
 const d=new Date(value);return Number.isFinite(d.getTime())?new Intl.DateTimeFormat('en-GB',{timeZone:'Asia/Ho_Chi_Minh',dateStyle:'short',timeStyle:'medium'}).format(d)+' (ICT)':'Unavailable';
}
export function validationOutcome(b:{status:string;jobStatus?:string|null;totalRows:number;errorCount:number;warningCount:number}):{kind:'success'|'error'|'warning';text:string}|null {
 if(b.jobStatus==='FAILED')return {kind:'error',text:'Validation failed. Please contact IT and check History before retrying.'};
 if(b.status==='INVALID')return {kind:'error',text:`File received, but validation failed (${b.errorCount} errors). Review Issues before uploading a corrected file.`};
 if(b.status==='READY'&&b.jobStatus==='SUCCEEDED'&&b.errorCount===0)return {kind:'success',text:`Upload and validation successful: ${b.totalRows} rows, ${b.warningCount} warnings. Review and confirm to make the data active.`};
 return null;
}

export const requiresPoHandoff=(family:string)=>family==='nk';
export function orderedIssues(items:Issue[],filter:'all'|'error'|'warning'='all') {
 const rank=(i:Issue)=>i.severity==='ERROR'?0:i.severity==='WARNING'?1:2;
 return items.filter(i=>filter==='all'||i.severity===(filter==='error'?'ERROR':'WARNING')).sort((a,b)=>rank(a)-rank(b));
}
export function issuePage(items:Issue[],filter:'all'|'error'|'warning',page=1):Page<Issue>{
 const list=orderedIssues(items,filter),pageSize=50,actual=Math.min(Math.max(1,page),Math.max(1,Math.ceil(list.length/pageSize)));
 return {page:actual,pageSize,total:list.length,items:list.slice((actual-1)*pageSize,actual*pageSize)};
}
export function templateFileName(label:string,workspace:string,period:string){
 if(!validMonth(period))throw Error('Invalid template period.');
 return `${label.replace(/ /g,'_')}${workspace==='Finance'?'':'_'+workspace.replace(/ /g,'_')}_${period}.xlsx`;
}
export function trackingCsv(items:Issue[]){
 const cell=(value:unknown)=>{let s=String(value??'');if(/^[\s\u0000-\u001f]*[=+@-]|^[\t\r\n]/.test(s))s="'"+s;return '"'+s.replace(/"/g,'""')+'"';};
 return '\uFEFF'+[['Severity','Sheet','Excel row','Column','Code','Message'],...orderedIssues(items).map(i=>[i.severity,i.sheetName,i.recordNumber,i.columnName,i.issueCode,i.message])].map(row=>row.map(cell).join(',')).join('\r\n');
}

const poCheckHeaders=new Set(['receipt num','invoice no.','po currency','po curr','invoice amount','purchase functional amount','invoice functional amount']);
export function poMissingCells(row:Row){
 return row.rawCells.filter(c=>poCheckHeaders.has(norm(c.header))&&(c.text===null||c.text.trim()===''));
}
export function poMissingTracking(row:Row):Issue[]{
 return poMissingCells(row).map(c=>({severity:'CHECK',issueCode:'PO_BLANK_REVIEW',recordNumber:row.recordNumber,sheetName:row.sheetName,columnName:c.header,message:`${excelColumn(c.ordinal)}${row.recordNumber}: Blank value; check original Finance data (not automatically an error).`}));
}
