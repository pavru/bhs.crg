import { describe, expect, it } from 'vitest';
import { readPublicInvitation } from './publicInvitation';

describe('публичное Android-приглашение', () => {
  it('открывает Android с адресом своего узла и кодом из фрагмента', () => {
    const url = new URL('https://field.example:8443/m/join#invitationCode=Code_123&expiresAt=2026-11-30T01%3A02%3A03Z');
    const invitation = readPublicInvitation(url);
    expect(invitation).toEqual({
      address: 'https://field.example:8443',
      code: 'Code_123',
      intent: 'intent://join?serverUrl=https%3A%2F%2Ffield.example%3A8443&transport=https-system&invitationCode=Code_123&expiresAt=2026-11-30T01%3A02%3A03Z#Intent;scheme=bhs-crg-field;package=biz.bimhouse.crg.fieldapp;end',
    });
  });

  it.each([
    'http://field.example/m/join#invitationCode=abc',
    'https://field.example/m/join?invitationCode=abc',
    'https://field.example/m/join#invitationCode=abc&serverUrl=https://another.example',
    'https://field.example/m/join#invitationCode=abc&invitationCode=def',
    'https://field.example/m/join#invitationCode=abc%3Bend',
    'https://field.example/m/join#invitationCode=abc&expiresAt=bad',
  ])('отклоняет %s', value => {
    expect(readPublicInvitation(new URL(value))).toBeNull();
  });
});
