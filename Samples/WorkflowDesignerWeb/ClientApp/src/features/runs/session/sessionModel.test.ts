import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { TurnDto } from '../../../api/types';
import { isOpenTurn, loadLastSession, saveLastSession, singleTextProperty, splitAnswerBlocks, turnMeta, userMessageText } from './sessionModel';

beforeEach(() => window.localStorage.clear());

describe('singleTextProperty', () => {
  it('solo con UNA propiedad de texto obligatoria', () => {
    expect(singleTextProperty({ type: 'object', properties: { message: { type: 'string' } }, required: ['message'] })).toBe('message');
    expect(singleTextProperty({ type: 'object', properties: { message: { type: 'string' } } })).toBeNull();
    expect(singleTextProperty({ type: 'object', properties: { n: { type: 'number' } }, required: ['n'] })).toBeNull();
    expect(
      singleTextProperty({ type: 'object', properties: { a: { type: 'string' }, b: { type: 'string' } }, required: ['a', 'b'] }),
    ).toBeNull();
    expect(singleTextProperty(null)).toBeNull();
  });
});

describe('userMessageText', () => {
  it('texto de la propiedad única o JSON compacto', () => {
    expect(userMessageText({ message: 'hola' }, 'message')).toBe('hola');
    expect(userMessageText({ message: 'hola', extra: 1 }, null)).toBe('{"message":"hola","extra":1}');
    expect(userMessageText({ n: 1 }, 'message')).toBe('{"n":1}');
    expect(userMessageText('suelto', null)).toBe('suelto');
  });
});

describe('splitAnswerBlocks', () => {
  it('separa texto y bloques de código, con el lenguaje', () => {
    const blocks = splitAnswerBlocks('Mira:\n\n```ts\nconst a = 1;\n```\nY ya.');
    expect(blocks).toEqual([
      { kind: 'text', text: 'Mira:' },
      { kind: 'code', lang: 'ts', text: 'const a = 1;' },
      { kind: 'text', text: 'Y ya.' },
    ]);
  });

  it('un bloque sin cerrar llega hasta el final; sin código es un solo texto con sus saltos de línea', () => {
    expect(splitAnswerBlocks('a\n```\nx\ny')).toEqual([
      { kind: 'text', text: 'a' },
      { kind: 'code', lang: '', text: 'x\ny' },
    ]);
    expect(splitAnswerBlocks('uno\ndos')).toEqual([{ kind: 'text', text: 'uno\ndos' }]);
  });
});

describe('turnMeta', () => {
  const base: TurnDto = { n: 1, runId: 'r', status: 'completed', input: {}, startedAt: '2026-10-18T10:00:00Z' };
  it('solo lo que se conoce', () => {
    expect(turnMeta(base)).toEqual([]);
    expect(turnMeta({ ...base, durationMs: 1500, promptTokens: 100, completionTokens: 50, costUsd: 0.05 })).toEqual(['1.5 s', '150 tokens', '$0.0500']);
  });
  it('isOpenTurn: en curso o suspendido', () => {
    expect(isOpenTurn({ ...base, status: 'running' })).toBe(true);
    expect(isOpenTurn({ ...base, status: 'suspended' })).toBe(true);
    expect(isOpenTurn(base)).toBe(false);
    expect(isOpenTurn(undefined)).toBe(false);
  });
});

describe('última sesión recordada', () => {
  it('guarda y olvida por workflow', () => {
    saveLastSession('a', 's-1');
    expect(loadLastSession('a')).toBe('s-1');
    expect(loadLastSession('b')).toBeNull();
    saveLastSession('a', null);
    expect(loadLastSession('a')).toBeNull();
  });

  it('con el almacenamiento bloqueado no lanza', () => {
    const spy = vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new Error('bloqueado');
    });
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new Error('bloqueado');
    });
    expect(loadLastSession('a')).toBeNull();
    expect(() => saveLastSession('a', 's-1')).not.toThrow();
    spy.mockRestore();
    vi.restoreAllMocks();
  });
});
