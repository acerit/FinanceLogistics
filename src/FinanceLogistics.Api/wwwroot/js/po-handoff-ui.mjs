// UI guard only: the server authorizes every request and validates the active batch.
const sites = {
  NK_1000: { site:'1000', sourceValue:'AGBS', width:44, profile:'NK_1000_HEADER1_44_V7' },
  NK_6000: { site:'6000', sourceValue:'CSS', width:31, profile:'NK_6000_HEADER1_31_V5' }
};
const xlsx='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet';
export function handoffSelection({sourceCode,periodId,periodCode,requirement,policy,profile}) {
  if (!Object.hasOwn(sites,sourceCode)) return null;
  const site=sites[sourceCode];
  if (typeof periodId!=='string' || !/^[1-9]\d{0,9}$/.test(periodId) || Number(periodId)>2147483647 ||
      typeof periodCode!=='string' || !/^\d{4}-(0[1-9]|1[0-2])$/.test(periodCode) || periodCode.startsWith('0000-') || periodCode==='9999-12') return null;
  const [year,month]=periodCode.split('-').map(Number);
  const next=`${String(month===12?year+1:year).padStart(4,'0')}-${String(month===12?1:month+1).padStart(2,'0')}-01`;
  if (!requirement || String(requirement.periodId)!==periodId || requirement.sourceCode!==sourceCode ||
      requirement.scopeCode!==`SITE_${site.site}` || requirement.periodStatus!=='OPEN' ||
      policy?.ingestionMode!=='SNAPSHOT' || policy?.periodMode!=='SELECTED_MONTH' ||
      policy.coverageStart!==`${periodCode}-01` || policy.coverageEndExclusive!==next || profile!==site.profile) return null;
  return Object.freeze({...site,periodId,periodCode,
    key:JSON.stringify([sourceCode,periodId,periodCode,requirement.requirementId,profile]),
    path:`/api/logistics/nk/${sourceCode}/periods/${periodId}/po-handoff`,
    fileName:`Import_${site.site}_${periodCode}.xlsx`});
}
export async function downloadHandoff(api,selection,isCurrent,save) {
  if (!selection || !isCurrent()) return false;
  const blob=await api.download(selection.path);
  if (!isCurrent()) return false;
  if (!(blob instanceof Blob) || blob.type.toLowerCase()!==xlsx || blob.size<4 || blob.size>10*1024*1024)
    throw new Error('INVALID_HANDOFF_RESPONSE');
  const signature=new Uint8Array(await blob.slice(0,4).arrayBuffer());
  if (!isCurrent()) return false;
  if (signature[0]!==0x50 || signature[1]!==0x4b || signature[2]!==3 || signature[3]!==4)
    throw new Error('INVALID_HANDOFF_RESPONSE');
  save(blob,selection.fileName);
  return true;
}
export function handoffErrorMessage(error) {
  if (error?.status===401) return 'Your session has expired. Sign in again and reopen the Import page.';
  if (error?.status===403) return 'You do not have access to this site.';
  if (error?.status===404) return 'The selected source or reporting period is unavailable.';
  if (error?.status===409) {
    if (error.code==='HANDOFF_DISABLED') return 'PO Handoff download is not available yet.';
    if (error.code==='HANDOFF_NO_SITE_ROWS') return 'No PO Handoff data for this site in the selected period. This does not complete the submission.';
    return 'PO Handoff is unavailable. Contact Finance or IT.';
  }
  if (error?.code==='NETWORK_ERROR') return 'Unable to connect to the server. Try again.';
  if (error?.message==='INVALID_HANDOFF_RESPONSE') return 'The server did not return a valid XLSX download. Contact IT.';
  return 'PO Handoff download failed. Contact IT.';
}
