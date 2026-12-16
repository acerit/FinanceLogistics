import {test} from 'node:test';
import assert from 'node:assert/strict';
import {createHash,webcrypto,randomBytes} from 'node:crypto';
import {uploadSha256,uploadUuid} from '../../src/FinanceLogistics.Api/wwwroot/js/upload-crypto.mjs';
const httpCrypto={getRandomValues:a=>webcrypto.getRandomValues(a)};
test('HTTP fallback matches SHA256 across padding boundaries and 10MiB limit',async()=>{
 for(const size of [0,1,55,56,63,64,65,1024,10485760]){
  const bytes=randomBytes(size);const file=new Blob([bytes]);const expected=createHash('sha256').update(bytes).digest('hex');
  assert.equal(await uploadSha256(file,httpCrypto),expected);assert.equal(await uploadSha256(file,webcrypto),expected);
 }
 await assert.rejects(uploadSha256(new Blob([new Uint8Array(10485761)]),httpCrypto));
});
test('HTTP fallback uses CSPRNG and correct UUID version/variant',()=>{
 const ids=new Set(Array.from({length:100},()=>uploadUuid(httpCrypto)));
 assert.equal(ids.size,100);for(const id of ids)assert.match(id,/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
 assert.throws(()=>uploadUuid({}));
});
