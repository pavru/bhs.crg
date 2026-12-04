export function readPublicInvitation(url: URL) {
  if (url.protocol !== 'https:' || url.username || url.password || url.search ||
      (url.pathname !== '/m/join' && url.pathname !== '/m/join.html')) return null;

  const fields = new URLSearchParams(url.hash.slice(1));
  for (const key of fields.keys()) {
    if ((key !== 'invitationCode' && key !== 'expiresAt') || fields.getAll(key).length !== 1) return null;
  }
  const code = fields.get('invitationCode');
  const expiresAt = fields.get('expiresAt');
  if (!code || !/^[A-Za-z0-9_-]{1,256}$/.test(code)) return null;
  if (expiresAt !== null && !/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$/.test(expiresAt)) return null;
  if (expiresAt !== null && !Number.isFinite(Date.parse(expiresAt))) return null;
  const query = new URLSearchParams({
    serverUrl: url.origin, transport: 'https-system', invitationCode: code,
  });
  if (expiresAt !== null) query.set('expiresAt', expiresAt);
  return {
    address: url.origin,
    code,
    intent: 'intent://join?' + query.toString() + '#Intent;scheme=bhs-crg-field;package=biz.bimhouse.crg.fieldapp;end',
  };
}
