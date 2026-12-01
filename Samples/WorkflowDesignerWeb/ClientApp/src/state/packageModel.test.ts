import { describe, expect, it } from 'vitest';
import { importNameFor, isTrustSummaryEmpty, trustSummary } from './packageModel';

describe('importNameFor', () => {
  it('quita la extensión y deja un nombre de paquete válido', () => {
    expect(importNameFor('advanced-story.zip')).toBe('advanced-story');
    expect(importNameFor('Mi flujo (2).ZIP')).toBe('Mi-flujo-2');
    expect(importNameFor('a..b.zip')).toBe('a.b');
  });

  it('si no queda nada utilizable, propone un nombre genérico', () => {
    expect(importNameFor('???.zip')).toBe('paquete-importado');
    expect(importNameFor('.zip')).toBe('paquete-importado');
  });

  it('recorta a 100 caracteres', () => {
    expect(importNameFor(`${'x'.repeat(150)}.zip`)).toHaveLength(100);
  });
});

describe('trustSummary', () => {
  it('lista los procesos MCP Stdio, los servidores remotos y las carpetas de FileTools', () => {
    const summary = trustSummary({
      trusted: false,
      required: true,
      hash: 'h',
      mcp: [
        { name: 'docs', transportType: 'Stdio', command: 'npx', arguments: ['-y', '@example/docs-mcp'] },
        { name: 'remoto', transportType: 'StreamableHttp', url: 'https://x.test/mcp' },
      ],
      fileToolsRoot: 'C:/work',
      fileToolsDirectories: ['${HOME}/docs'],
    });
    expect(summary.commands).toEqual([{ server: 'docs', command: 'npx -y @example/docs-mcp' }]);
    expect(summary.urls).toEqual([{ server: 'remoto', url: 'https://x.test/mcp', transport: 'StreamableHttp' }]);
    expect(summary.folders).toEqual(['C:/work', '${HOME}/docs']);
    expect(isTrustSummaryEmpty(summary)).toBe(false);
  });

  it('un servidor sin nombre ni comando se enseña igualmente', () => {
    const summary = trustSummary({ trusted: false, required: true, hash: 'h', mcp: [{ name: ' ', transportType: 'Stdio' }] });
    expect(summary.commands).toEqual([{ server: '(sin nombre)', command: '' }]);
  });

  it('sin MCP ni carpetas, o sin información de confianza, no declara nada', () => {
    expect(isTrustSummaryEmpty(trustSummary({ trusted: true, required: false, hash: 'h' }))).toBe(true);
    expect(isTrustSummaryEmpty(trustSummary(null))).toBe(true);
  });
});

describe('trustSummary con plugins', () => {
  it('lleva los plugins que usa el paquete y ya no está vacío', () => {
    const summary = trustSummary({
      trusted: false,
      required: true,
      hash: 'h',
      plugins: [{ id: 'Example', version: '1.0.0', origin: 'folder', scope: 'explicit', folder: 'C:/ext/Example', sha512: `sha512-${'a'.repeat(86)}==`, steps: ['up'] }],
    });
    expect(summary.plugins).toHaveLength(1);
    expect(summary.plugins[0]!.steps).toEqual(['up']);
    expect(isTrustSummaryEmpty(summary)).toBe(false);
  });

  it('sin plugins el resumen sigue vacío', () => {
    expect(trustSummary({ trusted: true, required: false, hash: 'h' }).plugins).toEqual([]);
    expect(isTrustSummaryEmpty(trustSummary({ trusted: true, required: false, hash: 'h' }))).toBe(true);
  });
});
