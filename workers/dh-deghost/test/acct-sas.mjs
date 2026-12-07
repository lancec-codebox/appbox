// Azurite only: an account SAS (blob service, container+object) for the container URL. Azurite 3.x refuses a container (sr=c) SAS on a ?snapshot= read, which real Azure allows.
import { StorageSharedKeyCredential, generateAccountSASQueryParameters, AccountSASPermissions, AccountSASResourceTypes, AccountSASServices } from '@azure/storage-blob';
const cred = new StorageSharedKeyCredential('devstoreaccount1', 'Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==');
export const accountSas = () => generateAccountSASQueryParameters({ permissions: AccountSASPermissions.parse('racwlt'), resourceTypes: AccountSASResourceTypes.parse('co').toString(), services: AccountSASServices.parse('b').toString(), expiresOn: new Date(Date.now() + 6 * 3600e3), version: '2021-12-02' }, cred).toString();
if (import.meta.url === `file://${process.argv[1]}`) console.log(accountSas());
