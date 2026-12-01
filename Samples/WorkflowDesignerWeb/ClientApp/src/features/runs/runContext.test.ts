import { describe, expect, it } from 'vitest';
import { parseRunContext } from './runContext';
import { formatReviewData, parseResponseText } from './suspension';

describe('parseRunContext', () => {
  it('vacío = sin contexto', () => {
    expect(parseRunContext('', '')).toEqual({ ok: true, value: undefined });
    expect(parseRunContext('  ', '  ')).toEqual({ ok: true, value: undefined });
  });

  it('metadatos objeto y conversationId recortado', () => {
    expect(parseRunContext('{ "usuario": "ana" }', ' conv-1 ')).toEqual({ ok: true, value: { metadata: { usuario: 'ana' }, conversationId: 'conv-1' } });
    expect(parseRunContext('', 'c')).toEqual({ ok: true, value: { conversationId: 'c' } });
  });

  it('rechaza JSON roto y valores que no son objeto', () => {
    expect(parseRunContext('{', '')).toMatchObject({ ok: false, message: expect.stringContaining('JSON válido') });
    for (const text of ['[1]', '"x"', '3', 'null']) expect(parseRunContext(text, '')).toMatchObject({ ok: false, message: expect.stringContaining('objeto') });
  });
});

describe('suspension', () => {
  it('la respuesta es JSON si lo es y texto si no', () => {
    expect(parseResponseText('{"approved": true}')).toEqual({ ok: true, value: { approved: true } });
    expect(parseResponseText('42')).toEqual({ ok: true, value: 42 });
    expect(parseResponseText('Aprobado, gracias')).toEqual({ ok: true, value: 'Aprobado, gracias' });
    expect(parseResponseText('   ')).toMatchObject({ ok: false });
  });

  it('formatReviewData: JSON con sangría, texto tal cual, nada si no hay datos', () => {
    expect(formatReviewData({ a: 1 })).toBe('{\n  "a": 1\n}');
    expect(formatReviewData('texto')).toBe('texto');
    expect(formatReviewData(undefined)).toBeNull();
    expect(formatReviewData(null)).toBeNull();
  });
});
