export type Workspace = 'Finance' | 'Site 1000' | 'Site 6000' | 'IT';
export type Source = {code:string; label:string; scope:string; workspace:Workspace; date:string; family:'po'|'finance'|'nk'|'trade'; snapshot?:boolean};
export const SOURCES:Source[] = [
  {code:'PO_UPDATED',label:'PO_IMPORT',scope:'FINANCE_SHARED',workspace:'Finance',date:'Transaction Date',family:'po'},
  {code:'PO_EXPORT',label:'PO_EXPORT',scope:'FINANCE_SHARED',workspace:'Finance',date:'Created Date',family:'finance'},
  {code:'AP_REPORT',label:'AP Report',scope:'FINANCE_SHARED',workspace:'Finance',date:'GL Date',family:'finance'},
  {code:'RECEIPT_APPLICATION',label:'Receipt Application',scope:'FINANCE_SHARED',workspace:'Finance',date:'Apply GL Date',family:'finance'},
  {code:'SUPPLIER_PAYMENT_REGISTER',label:'Supplier Payment Register',scope:'FINANCE_SHARED',workspace:'Finance',date:'Payment Date',family:'finance'},
  {code:'EX_VND',label:'Payment VND',scope:'FINANCE_SHARED',workspace:'Finance',date:'Bank Date',family:'finance'},
  {code:'EX_USD',label:'Payment USD',scope:'FINANCE_SHARED',workspace:'Finance',date:'Bank Date',family:'finance'},
  ...(['1000','6000'] as const).flatMap(site => [
    {code:`NK_${site}`,label:'Import',date:'Transaction Date',family:'nk' as const},
    {code:`XK_${site}`,label:'Export',date:'Created Date',family:'trade' as const},
    {code:`OTHER_IMPORT_${site}`,label:'Other Import',date:'Receipt Date',family:'trade' as const},
    {code:`OTHER_EXPORT_${site}`,label:'Other Export',date:'Invoice Date',family:'trade' as const},
    ...(site==='1000'?[{code:'PIN_TEST_1000',label:'Pin Test',date:'As-of Snapshot',family:'trade' as const,snapshot:true}]:[])
  ].map(x=>({...x,scope:`SITE_${site}`,workspace:`Site ${site}` as Workspace})))
];
export function validateDate(value:string,period:string,snapshot=false):string {if(snapshot)return 'Snapshot — date check not applicable'; if(!value)return 'Required date is missing'; if(!/^\d{4}-\d{2}-\d{2}$/.test(value))return 'Invalid date';const d=new Date(value+'T00:00:00Z');if(!Number.isFinite(d.getTime())||d.toISOString().slice(0,10)!==value)return 'Invalid date';return value.slice(0,7)===period?'Valid reporting period':'Date is outside the selected reporting period';}
export function apiBase(source:Source):string {return source.family==='po'?'/api/po':source.family==='finance'?`/api/finance/${source.code}`:`/api/logistics/${source.family}/${source.code}`;}
export function periodBase(source:Source):string {return source.family==='po'?'/api/periods':apiBase(source)+'/periods';}
