import { describe, expect, it } from 'vitest';
import { collectIds, findStep } from '../domain';
import { containersOf, sampleDocument, specs, step } from '../test/documents';
import {
  HISTORY_LIMIT,
  initialWorkflowState,
  isDirty,
  selectedIdsOf,
  workflowReducer,
  type WorkflowAction,
  type WorkflowState,
} from './workflowReducer';

const run = (state: WorkflowState, ...actions: WorkflowAction[]) => actions.reduce(workflowReducer, state);
const loaded = () =>
  workflowReducer(initialWorkflowState(), { type: 'load', document: sampleDocument(), layout: null, fileName: 'sample', containerSpecs: specs });

describe('workflowReducer', () => {
  it('load vacía el historial, no queda sin guardar y conserva las posiciones guardadas', () => {
    const state = workflowReducer(initialWorkflowState(), {
      type: 'load',
      document: sampleDocument(),
      layout: { version: 1, positions: { a: { x: 9, y: 9 } }, collapsed: ['loop'], direction: 'LR' },
      fileName: 'sample',
      containerSpecs: specs,
    });
    expect(state.fileName).toBe('sample');
    expect(isDirty(state)).toBe(false);
    expect(state.past).toEqual([]);
    expect(state.present.layout).toEqual({ version: 1, positions: { a: { x: 9, y: 9 } }, collapsed: ['loop'], direction: 'LR' });
  });

  it('load con dirty marca un workflow nuevo como sin guardar', () => {
    const state = workflowReducer(initialWorkflowState(), { type: 'load', document: { name: 'n', steps: [] }, layout: null, dirty: true });
    expect(isDirty(state)).toBe(true);
  });

  it('addStep genera id único, inicializa contenedores y selecciona (sin posición: el layout es automático)', () => {
    const state = run(loaded(), {
      type: 'addStep',
      tag: 'SwitchStep',
      containers: containersOf('SwitchStep'),
    });
    expect(state.selection).toBe('SwitchStep_1');
    expect(findStep(state.present.document, 'SwitchStep_1')!.containers).toEqual({ cases: {}, default: [] });
    expect(state.present.layout.positions).toEqual({});
    expect(isDirty(state)).toBe(true);
  });

  it('deshacer y rehacer restauran documento, layout y estado de guardado', () => {
    const base = loaded();
    const edited = run(base, { type: 'removeStep', id: 'b' });
    expect(collectIds(edited.present.document)).not.toContain('b');
    const undone = run(edited, { type: 'undo' });
    expect(undone.present).toBe(base.present);
    expect(isDirty(undone)).toBe(false);
    const redone = run(undone, { type: 'redo' });
    expect(redone.present).toBe(edited.present);
    expect(isDirty(redone)).toBe(true);
    expect(run(base, { type: 'undo' })).toBe(base);
  });

  it('una edición nueva tras deshacer borra el futuro', () => {
    const state = run(loaded(), { type: 'removeStep', id: 'b' }, { type: 'undo' }, { type: 'removeStep', id: 'a' });
    expect(state.future).toEqual([]);
  });

  it('markSaved fija la revisión guardada; deshacer después vuelve a marcar sin guardar', () => {
    const saved = run(loaded(), { type: 'removeStep', id: 'b' }, { type: 'markSaved', fileName: 'otro' });
    expect(isDirty(saved)).toBe(false);
    expect(saved.fileName).toBe('otro');
    expect(isDirty(run(saved, { type: 'undo' }))).toBe(true);
  });

  it('una edición inválida no cambia nada y deja el mensaje', () => {
    const base = loaded();
    const state = run(base, { type: 'connect', from: 'a', to: 'l1' });
    expect(state.present).toBe(base.present);
    expect(state.lastEditError).toMatch(/misma lista/);
    expect(run(state, { type: 'clearEditError' }).lastEditError).toBeNull();
    expect(run(state, { type: 'connect', from: 'a', to: 'sw' }).lastEditError).toBeNull();
  });

  it('renombrar mueve el plegado y la selección al id nuevo', () => {
    const state = run(loaded(), { type: 'toggleCollapsed', id: 'loop' }, { type: 'select', id: 'loop' }, { type: 'updateStep', id: 'loop', patch: { id: 'bucle' } });
    expect(state.selection).toBe('bucle');
    expect(state.present.layout.collapsed).toEqual(['bucle']);
  });

  it('quitar el step seleccionado (o su padre) limpia la selección y los plegados de su subárbol', () => {
    const state = run(loaded(), { type: 'toggleCollapsed', id: 'loop' }, { type: 'select', id: 'l1' }, { type: 'removeStep', id: 'loop' });
    expect(state.selection).toBeNull();
    expect(state.present.layout.collapsed).toEqual([]);
  });

  it('plegar y desplegar son ediciones deshacibles; el layout de lo demás se deriva, no se guarda', () => {
    const folded = run(loaded(), { type: 'toggleCollapsed', id: 'loop' });
    expect(folded.present.layout.collapsed).toEqual(['loop']);
    expect(folded.present.layout.positions).toEqual({});
    expect(run(folded, { type: 'toggleCollapsed', id: 'loop' }).present.layout.collapsed).toEqual([]);
    expect(run(folded, { type: 'undo' }).present.layout.collapsed).toBeUndefined();
  });

  it('seleccionar y mover la vista no entran en el historial ni ensucian', () => {
    const state = run(loaded(), { type: 'select', id: 'a' }, { type: 'setViewport', viewport: { x: 1, y: 2, zoom: 1.5 } });
    expect(state.past).toEqual([]);
    expect(isDirty(state)).toBe(false);
    expect(state.present.layout.viewport).toEqual({ x: 1, y: 2, zoom: 1.5 });
  });

  it('deshacer quita la selección si el step ya no existe', () => {
    const state = run(loaded(), { type: 'addStep', tag: 'LlmStep', containers: [] }, { type: 'undo' });
    expect(state.selection).toBeNull();
  });

  it('el historial está acotado', () => {
    let state = loaded();
    for (let i = 0; i < HISTORY_LIMIT + 10; i++) state = run(state, { type: 'setName', name: `n${i}` });
    expect(state.past).toHaveLength(HISTORY_LIMIT);
  });

  it('setDirection guarda la dirección del layout (deshacible; repetirla no ensucia) y las claves de mapa se gestionan', () => {
    const base = loaded();
    expect(run(base, { type: 'setDirection', direction: 'TB' }).present).toBe(base.present);
    let state = run(base, { type: 'setDirection', direction: 'LR' });
    expect(state.present.layout.direction).toBe('LR');
    expect(isDirty(state)).toBe(true);
    expect(run(state, { type: 'undo' }).present.layout.direction).toBeUndefined();
    state = run(state, { type: 'addSlot', stepId: 'sw', container: 'cases', key: 'z' }, { type: 'renameSlot', stepId: 'sw', container: 'cases', from: 'z', to: 'w' });
    expect(Object.keys(findStep(state.present.document, 'sw')!.containers!.cases!)).toEqual(['x', 'y', 'w']);
    state = run(state, { type: 'removeSlot', stepId: 'sw', container: 'cases', key: 'w' });
    expect(Object.keys(findStep(state.present.document, 'sw')!.containers!.cases!)).toEqual(['x', 'y']);
  });
});

describe('workflowReducer: origen del aviso de edición', () => {
  it('el rechazo lleva su origen, cambiar de selección lo descarta y una edición válida lo limpia', () => {
    const canvas = run(loaded(), { type: 'connect', from: 'a', to: 'l1' });
    expect(canvas.lastEditError).toMatch(/misma lista/);
    expect(canvas.lastEditSource).toBe('canvas');

    const inspector = run(loaded(), { type: 'updateStep', id: 'a', patch: { id: 'b' }, source: 'inspector' });
    expect(inspector.lastEditError).toMatch(/Ya existe/);
    expect(inspector.lastEditSource).toBe('inspector');

    expect(run(inspector, { type: 'select', id: 'a' }).lastEditError).toBeNull();
    expect(run(inspector, { type: 'select', id: 'a' }).lastEditSource).toBeNull();
    expect(run(inspector, { type: 'updateStep', id: 'a', patch: { id: 'a2' }, source: 'inspector' }).lastEditSource).toBeNull();
  });

  it('las acciones con catálogo crean el contenedor ausente y lo podan al vaciarse', () => {
    const doc = sampleDocument();
    const sw = findStep(doc, 'sw')!;
    const { default: _d, ...containers } = sw.containers!;
    const bare = { ...doc, steps: doc.steps.map((s) => (s.id === 'sw' ? { ...sw, containers } : s)) };
    const base = workflowReducer(initialWorkflowState(), { type: 'load', document: bare, layout: null, containerSpecs: specs });
    const slot = { stepId: 'sw', container: 'default' };
    const added = run(base, { type: 'moveStep', id: 'a', parent: slot, containerSpecs: specs });
    expect(added.lastEditError).toBeNull();
    expect(findStep(added.present.document, 'sw')!.containers!.default).toHaveLength(1);
    const back = run(added, { type: 'moveStep', id: 'a', parent: null, containerSpecs: specs });
    expect(findStep(back.present.document, 'sw')!.containers).not.toHaveProperty('default');
  });
});

describe('workflowReducer: el orden de la lista es el de ejecución', () => {
  const linear = () =>
    workflowReducer(initialWorkflowState(), {
      type: 'load',
      document: { name: 'l', steps: [step('A'), step('B'), step('C')] },
      layout: null,
      containerSpecs: specs,
    });
  const ids = (state: WorkflowState) => state.present.document.steps.map((s) => s.id);

  it('subir/bajar en la raíz (moveStep sin padre) reordena la lista; el layout no guarda nada', () => {
    // Bajar A: índice 1 sobre la lista sin A.
    const down = run(linear(), { type: 'moveStep', id: 'A', parent: null, index: 1, containerSpecs: specs });
    expect(ids(down)).toEqual(['B', 'A', 'C']);
    expect(down.present.layout.positions).toEqual({});
    const up = run(down, { type: 'moveStep', id: 'C', parent: null, index: 0, containerSpecs: specs });
    expect(ids(up)).toEqual(['C', 'B', 'A']);
  });

  it('subir/bajar en la lista de un contenedor reordena esa lista en un paso de historial', () => {
    const slot = { stepId: 'loop', container: 'steps' };
    const down = run(loaded(), { type: 'moveStep', id: 'l2', parent: slot, index: 0, containerSpecs: specs });
    expect((findStep(down.present.document, 'loop')!.containers!.steps as { id: string }[]).map((s) => s.id)).toEqual(['l2', 'l1']);
    expect(down.past).toHaveLength(1);
  });

  it('conectar reordena; añadir al final o a mitad de lista inserta donde se pide', () => {
    const connected = run(linear(), { type: 'connect', from: 'C', to: 'A', containerSpecs: specs });
    expect(ids(connected)).toEqual(['B', 'C', 'A']);
    expect(connected.past).toHaveLength(1);

    const appended = run(linear(), { type: 'addStep', tag: 'ScriptStep', containers: [], containerSpecs: specs });
    expect(ids(appended)).toEqual(['A', 'B', 'C', 'ScriptStep_1']);

    const middle = run(linear(), { type: 'addStep', tag: 'ScriptStep', containers: [], containerSpecs: specs, index: 1 });
    expect(ids(middle)).toEqual(['A', 'ScriptStep_1', 'B', 'C']);
  });

  it('normalizeOrder: A, B(dependsOn A), C pasa a A, C, B sin dependsOn, en un paso de deshacer', () => {
    const legacy = workflowReducer(initialWorkflowState(), {
      type: 'load',
      document: { name: 'l', steps: [step('A'), step('B', 'LlmStep', { dependsOn: ['A'] }), step('C')] },
      layout: null,
      containerSpecs: specs,
    });
    // Orden escrito A, B, C; el motor (cola FIFO de ValidateAndOrder) ejecuta A, C, B.
    const normalized = run(legacy, { type: 'normalizeOrder', containerSpecs: specs });
    expect(ids(normalized)).toEqual(['A', 'C', 'B']);
    expect(findStep(normalized.present.document, 'B')!.dependsOn).toBeUndefined();
    expect(normalized.past).toHaveLength(1);
    const undone = run(normalized, { type: 'undo' });
    expect(undone.present.document).toBe(legacy.present.document);
  });

  it('disconnect siempre se rechaza con el aviso, sin tocar el documento', () => {
    const base = linear();
    const state = run(base, { type: 'disconnect', from: 'A', to: 'B' });
    expect(state.present).toBe(base.present);
    expect(state.lastEditError).toMatch(/moviendo el step/);
  });

  it('reordenar un YAML heredado conserva sus dependsOn (no se borran en silencio)', () => {
    const state = run(loaded(), { type: 'connect', from: 'sw', to: 'a', containerSpecs: specs });
    expect(ids(state)).toEqual(['b', 'loop', 'sw', 'a']);
    expect(findStep(state.present.document, 'b')!.dependsOn).toEqual(['a']);
    expect(findStep(state.present.document, 'loop')!.dependsOn).toEqual(['b']);
  });
});

describe('workflowReducer: insertSteps (plantillas)', () => {
  const loadedLinear = () =>
    workflowReducer(initialWorkflowState(), { type: 'load', document: { name: 'l', steps: [step('A'), step('B')] }, layout: null, containerSpecs: specs });
  const pair = () => [step('t1', 'ScriptStep'), step('t2', 'ScriptStep')];

  it('inserta todos los steps como UN solo paso de historial, en orden y desde el índice, y selecciona el primero', () => {
    const state = run(loadedLinear(), { type: 'insertSteps', steps: pair(), index: 1, containerSpecs: specs });
    expect(state.present.document.steps.map((s) => s.id)).toEqual(['A', 't1', 't2', 'B']);
    expect(state.selection).toBe('t1');
    expect(state.past).toHaveLength(1);
    const undone = run(state, { type: 'undo' });
    expect(undone.present.document.steps.map((s) => s.id)).toEqual(['A', 'B']);
    expect(undone.past).toHaveLength(0);
  });

  it('sin índice va al final; en un hueco de contenedor, al final de ese hueco', () => {
    const doc = { name: 'l', steps: [step('A'), step('G', 'GroupStep', { containers: { steps: [step('g1')] } })] };
    const base = workflowReducer(initialWorkflowState(), { type: 'load', document: doc, layout: null, containerSpecs: specs });
    expect(run(base, { type: 'insertSteps', steps: pair(), containerSpecs: specs }).present.document.steps.map((s) => s.id)).toEqual(['A', 'G', 't1', 't2']);
    const inGroup = run(base, { type: 'insertSteps', steps: pair(), parent: { stepId: 'G', container: 'steps' }, containerSpecs: specs });
    expect((findStep(inGroup.present.document, 'G')!.containers!.steps as { id: string }[]).map((s) => s.id)).toEqual(['g1', 't1', 't2']);
  });

  it('crea el hueco que el catálogo declara y el documento no tiene (default de un Switch)', () => {
    const doc = { name: 'l', steps: [step('S', 'SwitchStep', { properties: { on: 'x' }, containers: { cases: {} } })] };
    const base = workflowReducer(initialWorkflowState(), { type: 'load', document: doc, layout: null, containerSpecs: specs });
    const state = run(base, { type: 'insertSteps', steps: [step('t1', 'ScriptStep')], parent: { stepId: 'S', container: 'default' }, containerSpecs: specs });
    expect(findStep(state.present.document, 'S')!.containers!.default).toHaveLength(1);
  });

  it('es atómica: si un id ya existe no entra ninguno y queda el aviso', () => {
    const base = loadedLinear();
    const state = run(base, { type: 'insertSteps', steps: [step('t1', 'ScriptStep'), step('B', 'ScriptStep')], containerSpecs: specs });
    expect(state.present).toBe(base.present);
    expect(state.lastEditError).toMatch(/Ya existe un step con id «B»/);
  });

  it('una lista vacía no hace nada', () => {
    const base = loadedLinear();
    expect(run(base, { type: 'insertSteps', steps: [], containerSpecs: specs })).toBe(base);
  });
});

describe('workflowReducer: selección de rango (Mayús+clic)', () => {
  const state0 = () => run(loaded(), { type: 'select', id: 'a' });

  it('Mayús+clic sobre un hermano elige el rango de hermanos consecutivos, con el ancla como selección', () => {
    const state = run(state0(), { type: 'selectRange', id: 'loop' });
    expect(state.selection).toBe('a');
    expect(state.rangeSelection).toEqual(['a', 'b', 'loop']);
    expect(state.lastEditError).toBeNull();
  });

  it('funciona también dentro de un contenedor y hacia atrás', () => {
    const state = run(loaded(), { type: 'select', id: 'l2' }, { type: 'selectRange', id: 'l1' });
    expect(state.rangeSelection).toEqual(['l1', 'l2']);
  });

  it('con un step que no es hermano deja el rango como estaba y avisa', () => {
    const state = run(state0(), { type: 'selectRange', id: 'l1' });
    expect(state.rangeSelection).toEqual([]);
    expect(state.lastEditError).toMatch(/hermanos consecutivos/);
    expect(state.lastEditSource).toBe('canvas');
  });

  it('sin selección previa, Mayús+clic es una selección simple', () => {
    const state = run(loaded(), { type: 'selectRange', id: 'b' });
    expect(state.selection).toBe('b');
    expect(state.rangeSelection).toEqual([]);
  });

  it('el mismo step no forma rango', () => {
    expect(run(state0(), { type: 'selectRange', id: 'a' }).rangeSelection).toEqual([]);
  });

  it('una selección simple (también del mismo ancla), una edición o deshacer vacían el rango; la vista, no', () => {
    const ranged = run(state0(), { type: 'selectRange', id: 'b' });
    expect(run(ranged, { type: 'select', id: 'a' }).rangeSelection).toEqual([]);
    expect(run(ranged, { type: 'select', id: 'b' }).rangeSelection).toEqual([]);
    expect(run(ranged, { type: 'removeStep', id: 'sw' }).rangeSelection).toEqual([]);
    expect(run(ranged, { type: 'setViewport', viewport: { x: 1, y: 2, zoom: 1 } }).rangeSelection).toEqual(['a', 'b']);
    const edited = run(ranged, { type: 'removeStep', id: 'sw' });
    expect(run({ ...edited, rangeSelection: ['a', 'b'] }, { type: 'undo' }).rangeSelection).toEqual([]);
  });

  it('cargar otro documento vacía el rango', () => {
    const ranged = run(state0(), { type: 'selectRange', id: 'b' });
    expect(run(ranged, { type: 'load', document: sampleDocument(), layout: null, containerSpecs: specs }).rangeSelection).toEqual([]);
  });
});

describe('workflowReducer: selección múltiple (Ctrl/Cmd+clic y caja)', () => {
  const state0 = () => run(loaded(), { type: 'select', id: 'a' });
  const ids = (state: WorkflowState) => selectedIdsOf(state);

  it('selectedIds: vacío sin selección, el principal solo, el rango o el conjunto', () => {
    expect(ids(loaded())).toEqual([]);
    expect(ids(state0())).toEqual(['a']);
    expect(ids(run(state0(), { type: 'selectRange', id: 'loop' }))).toEqual(['a', 'b', 'loop']);
    expect(ids(run(state0(), { type: 'selectToggle', id: 'sw' }))).toEqual(['a', 'sw']);
  });

  it('selectToggle añade (y hace principal al último), quita, y con uno solo vuelve a selección simple', () => {
    const two = run(state0(), { type: 'selectToggle', id: 'l1' });
    expect(two.selection).toBe('l1');
    expect(two.multiSelection).toEqual(['a', 'l1']);
    const three = run(two, { type: 'selectToggle', id: 'sw' });
    expect(three.multiSelection).toEqual(['a', 'l1', 'sw']);
    // Quitar el principal: el principal pasa al último que queda.
    const removedMain = run(three, { type: 'selectToggle', id: 'sw' });
    expect(removedMain.multiSelection).toEqual(['a', 'l1']);
    expect(removedMain.selection).toBe('l1');
    // Quitar uno que no es el principal conserva el principal.
    expect(run(three, { type: 'selectToggle', id: 'a' }).selection).toBe('sw');
    // Queda uno: selección simple, sin conjunto.
    const one = run(removedMain, { type: 'selectToggle', id: 'l1' });
    expect(one.multiSelection).toEqual([]);
    expect(one.selection).toBe('a');
    // Quitar el último: sin selección.
    const none = run(one, { type: 'selectToggle', id: 'a' });
    expect(none.selection).toBeNull();
    expect(ids(none)).toEqual([]);
  });

  it('selectToggle sin selección previa selecciona el step, e ignora ids que no existen', () => {
    const state = run(loaded(), { type: 'selectToggle', id: 'b' });
    expect(state.selection).toBe('b');
    expect(state.multiSelection).toEqual([]);
    expect(run(state, { type: 'selectToggle', id: 'no-existe' })).toBe(state);
  });

  it('selectToggle parte del rango si lo había y lo sustituye por el conjunto', () => {
    const ranged = run(state0(), { type: 'selectRange', id: 'b' });
    const state = run(ranged, { type: 'selectToggle', id: 'sw' });
    expect(state.multiSelection).toEqual(['a', 'b', 'sw']);
    expect(state.rangeSelection).toEqual([]);
  });

  it('selectRange tras un conjunto lo sustituye por el rango', () => {
    const multi = run(state0(), { type: 'selectToggle', id: 'sw' });
    const state = run(multi, { type: 'selectRange', id: 'b' });
    expect(state.multiSelection).toEqual([]);
    expect(state.rangeSelection).toEqual(['b', 'loop', 'sw']);
  });

  it('selectMany sustituye el conjunto, deja de principal al último y descarta ids que no existen', () => {
    const state = run(state0(), { type: 'selectMany', ids: ['b', 'l2', 'fantasma', 'b'] });
    expect(state.multiSelection).toEqual(['b', 'l2']);
    expect(state.selection).toBe('l2');
    const single = run(state, { type: 'selectMany', ids: ['a'] });
    expect(single.multiSelection).toEqual([]);
    expect(single.selection).toBe('a');
    const empty = run(state, { type: 'selectMany', ids: [] });
    expect(empty.selection).toBeNull();
    expect(ids(empty)).toEqual([]);
  });

  it('select vuelve a un solo step, también si es el principal', () => {
    const multi = run(state0(), { type: 'selectToggle', id: 'sw' });
    expect(run(multi, { type: 'select', id: 'b' }).multiSelection).toEqual([]);
    const same = run(multi, { type: 'select', id: 'sw' });
    expect(same.multiSelection).toEqual([]);
    expect(ids(same)).toEqual(['sw']);
  });

  it('borrar un step depura el conjunto; si era el principal, pasa al último que queda; con uno solo no hay conjunto', () => {
    const multi = run(state0(), { type: 'selectToggle', id: 'b' }, { type: 'selectToggle', id: 'sw' });
    const removed = run(multi, { type: 'removeStep', id: 'sw' });
    expect(removed.multiSelection).toEqual(['a', 'b']);
    expect(removed.selection).toBe('b');
    const removedMiddle = run(multi, { type: 'removeStep', id: 'a' });
    expect(removedMiddle.multiSelection).toEqual(['b', 'sw']);
    expect(removedMiddle.selection).toBe('sw');
    const two = run(state0(), { type: 'selectToggle', id: 'sw' });
    const left = run(two, { type: 'removeStep', id: 'sw' });
    expect(left.multiSelection).toEqual([]);
    expect(left.selection).toBe('a');
    // Borrar el contenedor se lleva también a sus hijos seleccionados.
    const withChild = run(state0(), { type: 'selectToggle', id: 'l1' }, { type: 'selectToggle', id: 'b' });
    expect(run(withChild, { type: 'removeStep', id: 'loop' }).multiSelection).toEqual(['a', 'b']);
  });

  it('deshacer y rehacer depuran los ids que no existen en esa versión', () => {
    const added = run(state0(), { type: 'addStep', tag: 'ScriptStep', containers: containersOf('ScriptStep') });
    const newId = added.selection!;
    const multi = run(added, { type: 'selectToggle', id: 'a' }, { type: 'selectToggle', id: 'b' });
    expect(multi.multiSelection).toEqual([newId, 'a', 'b']);
    const undone = run(multi, { type: 'undo' });
    expect(undone.multiSelection).toEqual(['a', 'b']);
    expect(undone.selection).toBe('b');
    const redone = run(undone, { type: 'redo' });
    expect(redone.multiSelection).toEqual(['a', 'b']);
    expect(findStep(redone.present.document, newId)).toBeDefined();
  });

  it('renombrar un step seleccionado conserva el conjunto con el id nuevo', () => {
    const multi = run(state0(), { type: 'selectToggle', id: 'b' });
    const renamed = run(multi, { type: 'updateStep', id: 'a', patch: { id: 'a2' } });
    expect(renamed.multiSelection).toEqual(['a2', 'b']);
  });

  it('añadir un step deja atrás el conjunto (el nuevo es el principal); mover y la vista no lo tocan', () => {
    const multi = run(state0(), { type: 'selectToggle', id: 'b' });
    const added = run(multi, { type: 'addStep', tag: 'ScriptStep', containers: containersOf('ScriptStep') });
    expect(added.multiSelection).toEqual([]);
    expect(ids(added)).toEqual([added.selection]);
    expect(run(multi, { type: 'setViewport', viewport: { x: 1, y: 2, zoom: 1 } }).multiSelection).toEqual(['a', 'b']);
    expect(run(multi, { type: 'moveStep', id: 'a', containerSpecs: specs }).multiSelection).toEqual(['a', 'b']);
  });

  it('cargar otro documento vacía el conjunto', () => {
    const multi = run(state0(), { type: 'selectToggle', id: 'b' });
    expect(run(multi, { type: 'load', document: sampleDocument(), layout: null, containerSpecs: specs }).multiSelection).toEqual([]);
  });
  it('updateSteps edita varios steps en UN paso de historial y deshace de una vez', () => {
    const before = loaded();
    const after = run(before, { type: 'updateSteps', patches: [{ id: 'a', patch: { properties: { x: 1 } } }, { id: 'b', patch: { properties: { x: 1 } } }] });
    expect(findStep(after.present.document, 'a')!.properties.x).toBe(1);
    expect(findStep(after.present.document, 'b')!.properties.x).toBe(1);
    expect(after.past.length).toBe(before.past.length + 1);
    const undone = run(after, { type: 'undo' });
    expect(findStep(undone.present.document, 'a')!.properties.x).toBeUndefined();
    expect(findStep(undone.present.document, 'b')!.properties.x).toBeUndefined();
  });

  it('updateSteps es atómico: si un parche falla no se aplica ninguno y queda el error', () => {
    const before = loaded();
    const after = run(before, { type: 'updateSteps', patches: [{ id: 'a', patch: { properties: { x: 1 } } }, { id: 'nope', patch: { properties: { x: 1 } } }], source: 'inspector' });
    expect(after.present).toBe(before.present);
    expect(after.past.length).toBe(before.past.length);
    expect(after.lastEditError).toMatch(/nope/);
    expect(run(before, { type: 'updateSteps', patches: [] })).toBe(before);
  });
});

describe('posiciones libres en el reductor', () => {
  const placed = () => run(loaded(), { type: 'setPositions', positions: { a: { x: 500, y: 20 }, b: { x: 10, y: 10 } } });

  it('setPositions guarda solo posiciones (el documento es el mismo objeto), en un paso de historial; sin cambio efectivo no hay paso', () => {
    const before = loaded();
    const after = run(before, { type: 'setPositions', positions: { a: { x: 500, y: 20 } } });
    expect(after.present.document).toBe(before.present.document);
    expect(after.present.layout.positions).toEqual({ a: { x: 500, y: 20 } });
    expect(after.past.length).toBe(before.past.length + 1);
    expect(isDirty(after)).toBe(true);
    expect(run(after, { type: 'setPositions', positions: { a: { x: 500, y: 20 } } }).present).toBe(after.present);
    expect(run(after, { type: 'undo' }).present.layout.positions).toEqual({});
  });

  it('subir o bajar en la misma lista no toca las posiciones; cambiar de lista descarta la de ese step (es relativa a su padre)', () => {
    const base = placed();
    const order = (s: WorkflowState) => s.present.document.steps.map((x) => x.id);
    const swapped = run(base, { type: 'moveStep', id: 'a', parent: null, index: 1, containerSpecs: specs });
    expect(order(swapped)[1]).toBe('a');
    expect(swapped.present.layout.positions).toEqual(base.present.layout.positions);
    const inLoop = run(base, { type: 'moveStep', id: 'a', parent: { stepId: 'loop', container: 'steps' }, containerSpecs: specs });
    expect(inLoop.present.layout.positions).toEqual({ b: { x: 10, y: 10 } });
  });

  it('borrar quita la posición, renombrar la sigue y plegar no la toca', () => {
    const base = placed();
    expect(run(base, { type: 'removeStep', id: 'a', containerSpecs: specs }).present.layout.positions).toEqual({ b: { x: 10, y: 10 } });
    expect(run(base, { type: 'updateStep', id: 'a', patch: { id: 'a2' } }).present.layout.positions.a2).toEqual({ x: 500, y: 20 });
    expect(run(base, { type: 'toggleCollapsed', id: 'loop' }).present.layout.positions).toEqual(base.present.layout.positions);
  });

  it('arrange y setDirection olvidan todas las posiciones en un paso de deshacer; el orden no cambia', () => {
    const base = placed();
    const order = (s: WorkflowState) => s.present.document.steps.map((x) => x.id);
    const arranged = run(base, { type: 'arrange' });
    expect(arranged.present.layout.positions).toEqual({});
    expect(order(arranged)).toEqual(order(base));
    expect(arranged.past.length).toBe(base.past.length + 1);
    expect(run(arranged, { type: 'arrange' }).present).toBe(arranged.present);
    const horizontal = run(base, { type: 'setDirection', direction: 'LR' });
    expect(horizontal.present.layout).toMatchObject({ direction: 'LR', positions: {} });
    expect(run(horizontal, { type: 'undo' }).present.layout.positions).toEqual(base.present.layout.positions);
    // Repetir la dirección actual es «Ordenar».
    expect(run(base, { type: 'setDirection', direction: 'TB' }).present.layout.positions).toEqual({});
  });

  it('addStep con `at` en el primer nivel coloca la caja donde se soltó y fija las demás; dentro de un contenedor no guarda posición', () => {
    const base = loaded();
    const added = run(base, { type: 'addStep', tag: 'LlmStep', containers: [], containerSpecs: specs, at: { x: 700, y: 500 } });
    const id = added.selection!;
    expect(added.present.layout.positions[id]).toEqual({ x: 650, y: 460 });
    expect(Object.keys(added.present.layout.positions).sort()).toEqual(['a', 'b', id, 'loop', 'sw'].sort());
    expect(added.past.length).toBe(base.past.length + 1);
    const inLoop = run(base, { type: 'addStep', tag: 'LlmStep', containers: [], containerSpecs: specs, parent: { stepId: 'loop', container: 'steps' }, at: { x: 1, y: 1 } });
    expect(inLoop.present.layout.positions).toEqual({});
  });
});
