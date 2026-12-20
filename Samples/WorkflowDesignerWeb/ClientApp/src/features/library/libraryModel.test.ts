import { describe, expect, it } from 'vitest';
import { mockEnvironment } from '../../api/mockData';
import { conflictLabel, referencedVariables } from './libraryModel';

describe('libraryModel', () => {
  it('referencedVariables lista las ${VAR} de las claves y de los servidores MCP, ordenadas y sin repetir', () => {
    expect(referencedVariables(mockEnvironment)).toEqual(['DOCS_REGION', 'OPENROUTER_API_KEY']);
    expect(
      referencedVariables({
        Providers: { A: { ServiceType: 'openai', BaseUrl: 'x', ApiKey: '${WD_A_APIKEY}' }, B: { ServiceType: 'openai', BaseUrl: 'x', ApiKey: '${WD_A_APIKEY}' }, C: { ServiceType: 'openai', BaseUrl: 'x', ApiKey: '********' } },
        Profiles: {},
        Mcp: [{ Name: 's', Headers: { Authorization: 'Bearer ${WD_S_TOKEN}' } }],
      }),
    ).toEqual(['WD_A_APIKEY', 'WD_S_TOKEN']);
    expect(referencedVariables({ Providers: {}, Profiles: {} })).toEqual([]);
  });

  it('conflictLabel pone el tipo en castellano y deja uno desconocido tal cual', () => {
    expect(conflictLabel({ kind: 'provider', name: 'A' })).toBe('Proveedor «A»');
    expect(conflictLabel({ kind: 'mcp', name: 's' })).toBe('Servidor MCP «s»');
    expect(conflictLabel({ kind: 'otra', name: 'x' })).toBe('otra «x»');
  });
});
