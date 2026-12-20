import { describe, expect, it } from 'vitest';
import { sampleDocument, specs, step } from '../test/documents';
import { clickDestination, defaultDestination, describeSlot, insertionDestinations, missingRequiredParameters, parameterNameError, prefixError, siblingRange } from './templates';

const doc = () => ({
  ...sampleDocument(),
  steps: [...sampleDocument().steps, step('par', 'ParallelStep', { containers: { branches: [step('p1'), step('p2')] } }), step('grp', 'GroupStep')],
});

describe('siblingRange', () => {
  it('da los hermanos consecutivos entre el ancla y el destino, en orden de lista y sea cual sea el sentido', () => {
    expect(siblingRange(doc(), 'a', 'loop')).toEqual(['a', 'b', 'loop']);
    expect(siblingRange(doc(), 'loop', 'a')).toEqual(['a', 'b', 'loop']);
    expect(siblingRange(doc(), 'p1', 'p2')).toEqual(['p1', 'p2']);
  });

  it('con el mismo id devuelve ese solo; entre listas distintas o con un id que no existe, null', () => {
    expect(siblingRange(doc(), 'b', 'b')).toEqual(['b']);
    expect(siblingRange(doc(), 'a', 'l1')).toBeNull();
    expect(siblingRange(doc(), 'x1', 'y1')).toBeNull();
    expect(siblingRange(doc(), 'a', 'no-existe')).toBeNull();
  });
});

describe('insertionDestinations', () => {
  const list = insertionDestinations(doc(), 'b', specs);
  const labels = list.map((d) => d.label);

  it('con un step de la raíz seleccionado ofrece «tras él» primero y el final del primer nivel', () => {
    expect(list[0]).toMatchObject({ id: 'after:b', slot: null, index: 2 });
    expect(labels).toContain('Primer nivel, al final');
  });

  it('ofrece cada hueco de cada contenedor: caso y default de un Switch, rama de un Parallel, cuerpo de Loop y Group', () => {
    expect(labels).toEqual(
      expect.arrayContaining([
        'sw › cases: x (al final)',
        'sw › cases: y (al final)',
        'sw › default (al final)',
        'par › branches (al final)',
        'loop › steps (al final)',
        'grp › steps (al final)',
      ]),
    );
  });

  it('con un step anidado seleccionado ofrece «tras él» en su lista', () => {
    const nested = insertionDestinations(doc(), 'l1', specs)[0]!;
    expect(nested).toMatchObject({ id: 'after:l1', slot: { stepId: 'loop', container: 'steps' }, index: 1 });
    expect(nested.label).toBe('loop › steps, tras l1');
  });

  it('un Switch recién creado, sin default en el documento, ofrece el default que declara el catálogo', () => {
    const fresh = { name: 'n', steps: [step('s', 'SwitchStep', { containers: { cases: {} } })] };
    expect(insertionDestinations(fresh, null, specs).map((d) => d.label)).toContain('s › default (al final)');
  });

  it('el destino de «clic» sigue la regla de la paleta', () => {
    expect(clickDestination(doc(), null, specs).id).toBe('root:end');
    expect(clickDestination(doc(), 'a', specs).id).toBe('after:a');
    expect(clickDestination(doc(), 'loop', specs)).toMatchObject({ slot: { stepId: 'loop', container: 'steps' } });
    expect(defaultDestination(list, { slot: null })).toMatchObject({ id: 'root:end' });
  });
});

describe('describeSlot', () => {
  it('nombra el primer nivel, una lista y una entrada de un mapa', () => {
    expect(describeSlot(null)).toBe('Primer nivel');
    expect(describeSlot({ stepId: 'sw', container: 'default' })).toBe('sw › default');
    expect(describeSlot({ stepId: 'sw', container: 'cases', key: 'x' })).toBe('sw › cases: x');
  });
});

describe('reglas de nombres', () => {
  it('un nombre de parámetro sigue las del Core: identificador, sin id, type ni steps', () => {
    expect(parameterNameError('perfil')).toBeNull();
    expect(parameterNameError('_clave2')).toBeNull();
    expect(parameterNameError('')).toMatch(/Escribe/);
    expect(parameterNameError('2x')).toMatch(/letras/);
    expect(parameterNameError('con espacio')).toMatch(/letras/);
    for (const reserved of ['id', 'type', 'steps']) expect(parameterNameError(reserved)).toMatch(/reservado/);
  });

  it('un prefijo vacío vale; si no, empieza por letra o «_» y no pasa de 60', () => {
    expect(prefixError('')).toBeNull();
    expect(prefixError('revisar')).toBeNull();
    expect(prefixError('a.b-c_d')).toBeNull();
    expect(prefixError('1a')).not.toBeNull();
    expect(prefixError('con espacio')).not.toBeNull();
    expect(prefixError('a'.repeat(61))).toMatch(/60/);
  });
});

describe('missingRequiredParameters', () => {
  const schema = {
    type: 'object' as const,
    properties: { perfil: { type: 'string' as const }, texto: { type: 'string' as const, default: 'x' }, n: { type: 'integer' as const } },
    required: ['perfil', 'texto', 'n'],
  };

  it('los obligatorios sin valor ni defecto faltan; un texto vacío cuenta como sin valor', () => {
    expect(missingRequiredParameters(schema, {})).toEqual(['perfil', 'n']);
    expect(missingRequiredParameters(schema, { perfil: '' , n: 0 })).toEqual(['perfil']);
    expect(missingRequiredParameters(schema, { perfil: 'R', n: 3 })).toEqual([]);
    expect(missingRequiredParameters(undefined, {})).toEqual([]);
  });
});
