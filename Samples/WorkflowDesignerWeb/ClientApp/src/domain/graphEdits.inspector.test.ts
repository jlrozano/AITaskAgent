import { describe, expect, it } from 'vitest';
import { sampleDocument } from '../test/documents';
import { slotKeyError, stepIdError, updateStep } from './graphEdits';
import { findStep } from './documentTree';

describe('stepIdError', () => {
  const doc = sampleDocument();
  it('acepta el mismo id y uno libre', () => {
    expect(stepIdError(doc, 'a', 'a')).toBeNull();
    expect(stepIdError(doc, 'a', 'nuevo')).toBeNull();
  });
  it('rechaza vacío, con barra, con espacios y repetido (también anidado)', () => {
    expect(stepIdError(doc, 'a', '')).toMatch(/vacío/);
    expect(stepIdError(doc, 'a', 'x/y')).toMatch(/«\/»/);
    expect(stepIdError(doc, 'a', ' a2')).toMatch(/espacios/);
    expect(stepIdError(doc, 'a', 'b')).toMatch(/Ya existe/);
    expect(stepIdError(doc, 'a', 'l1')).toMatch(/Ya existe/);
  });
});

describe('renombrar con referencias', () => {
  it('updateStep({id}) actualiza los dependsOn que apuntaban al step', () => {
    const next = updateStep(sampleDocument(), 'a', { id: 'z' });
    expect(findStep(next, 'b')!.dependsOn).toEqual(['z']);
  });
});

describe('slotKeyError', () => {
  it('valida vacío y duplicados sin mayúsculas, salvo la propia clave', () => {
    expect(slotKeyError(['x', 'y'], null, 'z')).toBeNull();
    expect(slotKeyError(['x', 'y'], null, '  ')).toMatch(/vacía/);
    expect(slotKeyError(['x', 'y'], null, 'X')).toMatch(/ya existe/);
    expect(slotKeyError(['x', 'y'], 'x', 'x')).toBeNull();
    expect(slotKeyError(['x', 'y'], 'x', 'Y')).toMatch(/ya existe/);
    expect(slotKeyError(['x', 'y'], 'x', 'X ')).toBeNull();
  });
});
