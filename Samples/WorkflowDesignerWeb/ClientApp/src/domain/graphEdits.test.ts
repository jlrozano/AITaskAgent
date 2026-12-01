import { describe, expect, it } from 'vitest';
import { containersOf, sampleDocument, specs, step } from '../test/documents';
import { collectIds, findStep, locateStep } from './documentTree';
import {
  EditError,
  addSlotKey,
  connect,
  createStepNode,
  disconnect,
  insertStep,
  moveStep,
  normalizeOrder,
  removeSlotKey,
  removeStep,
  renameSlotKey,
  updateStep,
} from './graphEdits';

describe('graphEdits', () => {
  it('crea steps con los contenedores vacíos del catálogo', () => {
    expect(createStepNode('s', 'SwitchStep', containersOf('SwitchStep'))).toEqual({
      id: 's',
      type: 'SwitchStep',
      properties: {},
      containers: { cases: {}, default: [] },
    });
    expect(createStepNode('l', 'LlmStep')).toEqual({ id: 'l', type: 'LlmStep', properties: {} });
  });

  it('inserta sin mutar el original y comparte lo que no cambia', () => {
    const doc = sampleDocument();
    const before = JSON.stringify(doc);
    const next = insertStep(doc, step('n'), { stepId: 'loop', container: 'steps' }, 1);
    expect(JSON.stringify(doc)).toBe(before);
    expect(findStep(next, 'loop')!.containers!.steps).toMatchObject([{ id: 'l1' }, { id: 'n' }, { id: 'l2' }]);
    expect(next.steps[0]).toBe(doc.steps[0]);
    expect(next.steps[3]).toBe(doc.steps[3]);
  });

  it('inserta en una clave de mapa y quita dependsOn fuera del primer nivel', () => {
    const next = insertStep(sampleDocument(), step('n', 'LlmStep', { dependsOn: ['a'] }), { stepId: 'sw', container: 'cases', key: 'x' });
    expect(locateStep(next, 'n')?.location.slot).toEqual({ stepId: 'sw', container: 'cases', key: 'x' });
    expect(findStep(next, 'n')!.dependsOn).toBeUndefined();
  });

  it('rechaza ids repetidos o con barra y huecos inexistentes', () => {
    const doc = sampleDocument();
    expect(() => insertStep(doc, step('l1'))).toThrow(EditError);
    expect(() => insertStep(doc, step('a/b'))).toThrow(/no es válido/);
    expect(() => insertStep(doc, step('z'), { stepId: 'a', container: 'steps' })).toThrow(/no existe/);
  });

  it('al quitar un step quita su subárbol y las dependencias hacia él', () => {
    const next = removeStep(sampleDocument(), 'b');
    expect(collectIds(next)).not.toContain('b');
    expect(findStep(next, 'loop')!.dependsOn).toBeUndefined();
    const nested = removeStep(sampleDocument(), 'loop');
    expect(collectIds(nested)).toEqual(['a', 'b', 'sw', 'x1', 'y1', 'd1']);
  });

  it('actualiza propiedades: fusiona, quita con undefined y null quita campos estructurales', () => {
    let doc = updateStep(sampleDocument(), 'a', { properties: { userPrompt: 'hola', profileName: 'X' }, outputSchema: 'S' });
    doc = updateStep(doc, 'a', { properties: { profileName: undefined }, outputSchema: null });
    expect(findStep(doc, 'a')).toEqual({ id: 'a', type: 'LlmStep', properties: { userPrompt: 'hola' } });
  });

  it('renombra y arrastra las dependencias', () => {
    const doc = updateStep(sampleDocument(), 'b', { id: 'b2' });
    expect(findStep(doc, 'loop')!.dependsOn).toEqual(['b2']);
    expect(() => updateStep(doc, 'a', { id: 'l1' })).toThrow(/Ya existe/);
    expect(() => updateStep(doc, 'l1', { dependsOn: ['a'] })).toThrow(/primer nivel/);
  });

  it('mueve entre huecos; al salir del primer nivel pierde dependencias en los dos sentidos', () => {
    const doc = moveStep(sampleDocument(), 'b', { stepId: 'sw', container: 'default' }, 0);
    expect(locateStep(doc, 'b')?.location).toMatchObject({ slot: { stepId: 'sw', container: 'default' }, index: 0 });
    expect(findStep(doc, 'b')!.dependsOn).toBeUndefined();
    expect(findStep(doc, 'loop')!.dependsOn).toBeUndefined();
  });

  it('reordena dentro del mismo hueco y saca al primer nivel', () => {
    const reordered = moveStep(sampleDocument(), 'l2', { stepId: 'loop', container: 'steps' }, 0);
    expect(findStep(reordered, 'loop')!.containers!.steps).toMatchObject([{ id: 'l2' }, { id: 'l1' }]);
    const out = moveStep(sampleDocument(), 'x1', null);
    expect(out.steps.map((s) => s.id)).toEqual(['a', 'b', 'loop', 'sw', 'x1']);
  });

  it('no mueve un step dentro de sí mismo', () => {
    expect(() => moveStep(sampleDocument(), 'sw', { stepId: 'sw', container: 'default' })).toThrow(/dentro de sí mismo/);
  });

  it('conectar A → B mueve B justo detrás de A en la misma lista (raíz o contenedor)', () => {
    const ids = (d: ReturnType<typeof sampleDocument>) => d.steps.map((s) => s.id);
    // Hacia delante y hacia atrás en la raíz.
    expect(ids(connect(sampleDocument(), 'a', 'sw'))).toEqual(['a', 'sw', 'b', 'loop']);
    expect(ids(connect(sampleDocument(), 'sw', 'a'))).toEqual(['b', 'loop', 'sw', 'a']);
    // Ya está detrás: no cambia nada.
    const doc = sampleDocument();
    expect(connect(doc, 'a', 'b')).toBe(doc);
    // Dentro de un contenedor.
    const inLoop = connect(sampleDocument(), 'l2', 'l1');
    expect(findStep(inLoop, 'loop')!.containers!.steps).toMatchObject([{ id: 'l2' }, { id: 'l1' }]);
    // El dependsOn heredado no se toca al reordenar.
    expect(findStep(connect(sampleDocument(), 'a', 'sw'), 'b')!.dependsOn).toEqual(['a']);
  });

  it('conectar steps de listas distintas o un step consigo mismo se rechaza', () => {
    const doc = sampleDocument();
    expect(() => connect(doc, 'a', 'l1')).toThrow(/misma lista/);
    expect(() => connect(doc, 'x1', 'y1')).toThrow(/misma lista/);
    expect(() => connect(doc, 'a', 'a')).toThrow(/sí mismo/);
    expect(() => connect(doc, 'a', 'nope')).toThrow(/No existe/);
  });

  it('borrar una arista no existe: disconnect siempre se rechaza explicando cómo cambiar el orden', () => {
    expect(() => disconnect(sampleDocument(), 'l1', 'l2')).toThrow(EditError);
    expect(() => disconnect(sampleDocument(), 'l1', 'l2')).toThrow(/moviendo el step/);
  });

  it('normalizeOrder: raíz al orden efectivo del motor y sin ningún dependsOn', () => {
    const legacy = {
      name: 'w',
      steps: [step('A'), step('B', 'LlmStep', { dependsOn: ['A'] }), step('g', 'GroupStep', { containers: { steps: [step('n', 'LlmStep', { dependsOn: ['A'] })] } }), step('C')],
    };
    const next = normalizeOrder(legacy);
    // Cola inicial [A, g, C]; A libera B, que entra al final.
    expect(next.steps.map((s) => s.id)).toEqual(['A', 'g', 'C', 'B']);
    expect(collectIds(next).some((id) => findStep(next, id)!.dependsOn !== undefined)).toBe(false);
    const linear = { name: 'w', steps: [step('A')] };
    expect(normalizeOrder(linear)).toBe(linear);
    const cyclic = { name: 'w', steps: [step('A', 'LlmStep', { dependsOn: ['B'] }), step('B', 'LlmStep', { dependsOn: ['A'] })] };
    expect(() => normalizeOrder(cyclic)).toThrow(/ciclo/);
  });

  it('gestiona las claves de un contenedor mapa', () => {
    let doc = addSlotKey(sampleDocument(), 'sw', 'cases', 'z');
    expect(Object.keys(findStep(doc, 'sw')!.containers!.cases!)).toEqual(['x', 'y', 'z']);
    expect(() => addSlotKey(doc, 'sw', 'cases', ' X ')).toThrow(/ya existe/);
    doc = renameSlotKey(doc, 'sw', 'cases', 'x', 'w');
    expect(Object.keys(findStep(doc, 'sw')!.containers!.cases!)).toEqual(['w', 'y', 'z']);
    doc = removeSlotKey(doc, 'sw', 'cases', 'w');
    expect(collectIds(doc)).not.toContain('x1');
    expect(() => addSlotKey(doc, 'loop', 'steps', 'k')).toThrow(EditError);
  });
});

describe('graphEdits: contenedores declarados por el catálogo y ausentes en el documento', () => {
  const withoutDefault = () => {
    const doc = sampleDocument();
    const sw = findStep(doc, 'sw')!;
    const { default: _d, ...containers } = sw.containers!;
    return { ...doc, steps: doc.steps.map((s) => (s.id === 'sw' ? { ...sw, containers } : s)) };
  };
  const slot = { stepId: 'sw', container: 'default' };

  it('insertar crea la lista vacía y la rellena', () => {
    const doc = withoutDefault();
    expect(findStep(doc, 'sw')!.containers).not.toHaveProperty('default');
    const next = insertStep(doc, step('n'), slot, undefined, specs);
    expect(findStep(next, 'sw')!.containers!.default).toMatchObject([{ id: 'n' }]);
    expect(findStep(doc, 'sw')!.containers).not.toHaveProperty('default');
  });

  it('mover a ese contenedor lo crea; sin catálogo o si el catálogo no lo declara, sigue siendo un error', () => {
    const next = moveStep(withoutDefault(), 'a', slot, 0, specs);
    expect(locateStep(next, 'a')?.location.slot).toEqual(slot);
    expect(() => moveStep(withoutDefault(), 'a', slot)).toThrow(/no existe/);
    expect(() => insertStep(withoutDefault(), step('n'), slot)).toThrow(/no existe/);
    expect(() => insertStep(sampleDocument(), step('z'), { stepId: 'a', container: 'steps' }, undefined, specs)).toThrow(/no existe/);
  });

  it('un hueco de mapa ausente crea el mapa con esa clave', () => {
    const doc = sampleDocument();
    const bare = { ...doc, steps: doc.steps.map((s) => (s.id === 'sw' ? { ...s, containers: { default: [] } } : s)) };
    const next = insertStep(bare, step('n'), { stepId: 'sw', container: 'cases', key: 'k' }, undefined, specs);
    expect(findStep(next, 'sw')!.containers!.cases).toMatchObject({ k: [{ id: 'n' }] });
  });

  it('quitar o sacar el último hijo elimina el contenedor opcional vacío y no el cuerpo ni los mapas', () => {
    const inserted = insertStep(withoutDefault(), step('n'), slot, undefined, specs);
    expect(findStep(removeStep(inserted, 'n', specs), 'sw')!.containers).not.toHaveProperty('default');
    expect(findStep(moveStep(inserted, 'n', null, undefined, specs), 'sw')!.containers).not.toHaveProperty('default');

    // El cuerpo de un Loop (único contenedor declarado) se conserva vacío; las claves de `cases` también.
    let doc = sampleDocument();
    for (const id of ['l1', 'l2']) doc = removeStep(doc, id, specs);
    expect(findStep(doc, 'loop')!.containers).toEqual({ steps: [] });
    doc = removeStep(removeStep(doc, 'x1', specs), 'd1', specs);
    expect(findStep(doc, 'sw')!.containers).toEqual({ cases: { x: [], y: [{ id: 'y1', type: 'LlmStep', properties: {} }] } });
  });

  it('sin catálogo no poda: el comportamiento anterior no cambia', () => {
    expect(findStep(removeStep(sampleDocument(), 'd1'), 'sw')!.containers).toHaveProperty('default', []);
  });
});
