import { describe, expect, it } from 'vitest';
import { groupSteps } from '../palette/paletteModel';
import { mockCatalog } from '../../api/mockData';
import { isTrustSummaryEmpty, trustSummary } from '../../state';
import { schemaToFields } from './schemaToFields';

describe('C# en el catálogo y en el modelo', () => {
  it('la pista x-editor code:csharp hace de code un editor de código en C#', () => {
    const step = mockCatalog.steps.find((s) => s.tag === 'CSharpStep')!;

    const [code] = schemaToFields(step.parameters, 'CSharpStep');

    expect(code).toMatchObject({ name: 'code', kind: 'code', language: 'csharp', required: true });
  });

  it('la paleta agrupa CSharpStep en su categoría «C#», entre Script y Sistema', () => {
    const groups = groupSteps(mockCatalog.steps);

    expect(groups.map((g) => g.label)).toEqual(['Flujo', 'LLM', 'Script', 'C#', 'Sistema']);
    expect(groups.find((g) => g.category === 'csharp')!.steps.map((s) => s.tag)).toEqual(['CSharpStep']);
  });

  it('el resumen de confianza cuenta el C# y deja de estar vacío por él', () => {
    const empty = trustSummary({ trusted: false, required: false, hash: 'h' });
    expect(isTrustSummaryEmpty(empty)).toBe(true);
    expect(empty.csharp).toEqual({ steps: [], shared: null });

    const withSteps = trustSummary({ trusted: false, required: true, hash: 'h', csharp: { steps: [{ stepId: 's', code: 'x', lineCount: 1, sha256: 'a'.repeat(64) }] } });
    expect(isTrustSummaryEmpty(withSteps)).toBe(false);

    const withShared = trustSummary({
      trusted: false,
      required: true,
      hash: 'h',
      csharp: { steps: [], shared: { stepId: null, code: 'class A {}', lineCount: 1, sha256: 'b'.repeat(64) } },
    });
    expect(isTrustSummaryEmpty(withShared)).toBe(false);
    expect(withShared.csharp.shared?.code).toBe('class A {}');
  });
});
