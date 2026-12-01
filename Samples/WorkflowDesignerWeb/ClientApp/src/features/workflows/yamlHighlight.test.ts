import { describe, expect, it } from 'vitest';
import { tokenizeYamlLine } from './yamlHighlight';

const kinds = (line: string) => tokenizeYamlLine(line).map((t) => t.kind);

describe('tokenizeYamlLine', () => {
  it('concatenar los tokens devuelve siempre la línea original', () => {
    const lines = ['', 'name: demo', '  - id: a # nota', '    script: "return 1;"', '# solo comentario', '- texto suelto', 'k: [1, 2]', `  "q k": 'v'`];
    for (const line of lines) {
      expect(tokenizeYamlLine(line).map((t) => t.text).join('')).toBe(line);
    }
  });
  it('clasifica clave, valores y comentarios', () => {
    expect(kinds('name: demo')).toEqual(['key', 'punct', 'text', 'string']);
    expect(kinds('timeoutMs: 5000')).toContain('number');
    expect(kinds('enabled: true')).toContain('const');
    expect(kinds('x: ~')).toContain('const');
    expect(kinds('  - id: a # nota')).toEqual(['punct', 'key', 'punct', 'text', 'string', 'comment']);
    expect(kinds('# hola')).toEqual(['comment']);
  });
  it('un # dentro de comillas no es comentario', () => {
    expect(kinds('a: "x # y"')).not.toContain('comment');
  });
});
