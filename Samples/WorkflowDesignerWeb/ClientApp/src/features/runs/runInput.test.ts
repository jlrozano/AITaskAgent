import { beforeEach, describe, expect, it, vi } from 'vitest';
import { loadLastInput, parseRunInput, saveLastInput } from './runInput';

describe('parseRunInput', () => {
  it('acepta JSON de cualquier tipo', () => {
    expect(parseRunInput('{ "a": 1 }')).toEqual({ ok: true, value: { a: 1 } });
    expect(parseRunInput('"texto"')).toEqual({ ok: true, value: 'texto' });
    expect(parseRunInput('null')).toEqual({ ok: true, value: null });
  });
  it('explica el vacío y el JSON roto', () => {
    expect(parseRunInput('  ')).toMatchObject({ ok: false, message: expect.stringContaining('vacía') });
    expect(parseRunInput('{ a: 1 }')).toMatchObject({ ok: false, message: expect.stringContaining('no es JSON válido') });
  });
});

describe('última entrada por workflow', () => {
  beforeEach(() => window.localStorage.clear());
  it('guarda y recupera por nombre', () => {
    saveLastInput('a', '{"x":1}');
    expect(loadLastInput('a')).toBe('{"x":1}');
    expect(loadLastInput('b')).toBeNull();
    expect(loadLastInput(null)).toBeNull();
  });
  it('no falla si el almacenamiento lanza', () => {
    const get = vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new Error('bloqueado');
    });
    const set = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new Error('bloqueado');
    });
    expect(loadLastInput('a')).toBeNull();
    expect(() => saveLastInput('a', 'x')).not.toThrow();
    get.mockRestore();
    set.mockRestore();
  });
});
