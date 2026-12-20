import { describe, expect, it } from 'vitest';
import type { ParameterCandidateDto } from '../../api/types';
import { chosenParameters, initialRows, rowErrors } from './saveModel';

const candidates: ParameterCandidateDto[] = [
  { key: 'profileName:b', kind: 'profile', stepId: 'b', property: 'profileName', value: 'Writer', suggestedName: 'perfil', selected: true },
  { key: 'contextKey:draft1', kind: 'contextKey', value: 'draft1', suggestedName: 'draft1', selected: false },
  { key: 'maxIterations:c', kind: 'maxIterations', stepId: 'c', property: 'maxIterations', value: 4, suggestedName: 'maxIterations', selected: false },
];

describe('saveModel', () => {
  it('parte de lo que marca el servidor (los perfiles) y de los nombres propuestos', () => {
    const rows = initialRows(candidates);
    expect(Object.entries(rows).map(([key, r]) => [key, r.selected, r.name])).toEqual([
      ['profileName:b', true, 'perfil'],
      ['contextKey:draft1', false, 'draft1'],
      ['maxIterations:c', false, 'maxIterations'],
    ]);
  });

  it('solo comprueba los marcados: nombre inválido o repetido', () => {
    const rows = initialRows(candidates);
    expect(rowErrors(rows)).toEqual({});
    rows['contextKey:draft1'] = { selected: true, name: 'perfil', description: '' };
    expect(rowErrors(rows)).toEqual({ 'contextKey:draft1': '«perfil» ya es el nombre de otro parámetro.' });
    rows['contextKey:draft1']!.name = 'steps';
    expect(rowErrors(rows)['contextKey:draft1']).toMatch(/reservado/);
    rows['contextKey:draft1']!.selected = false;
    expect(rowErrors(rows)).toEqual({});
  });

  it('envía los marcados con su nombre y la descripción solo si la hay', () => {
    const rows = initialRows(candidates);
    rows['maxIterations:c'] = { selected: true, name: 'n', description: '  Vueltas  ' };
    expect(chosenParameters(candidates, rows)).toEqual([
      { key: 'profileName:b', name: 'perfil' },
      { key: 'maxIterations:c', name: 'n', description: 'Vueltas' },
    ]);
  });
});
