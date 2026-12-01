import { describe, expect, it } from 'vitest';
import { formatHash, parseHash } from './useHashRoute';

describe('rutas del hash', () => {
  it('#/designer/<paquete> y #/config/<paquete>', () => {
    expect(parseHash('#/designer/mi-flujo')).toEqual({ view: 'designer', package: 'mi-flujo' });
    expect(parseHash('#/config/mi-flujo')).toEqual({ view: 'config', package: 'mi-flujo' });
    expect(formatHash({ view: 'designer', package: 'mi-flujo' })).toBe('#/designer/mi-flujo');
    expect(formatHash({ view: 'config', package: 'mi-flujo' })).toBe('#/config/mi-flujo');
  });

  it('sin paquete en la URL', () => {
    expect(parseHash('')).toEqual({ view: 'designer', package: null });
    expect(parseHash('#/designer')).toEqual({ view: 'designer', package: null });
    expect(parseHash('#/config')).toEqual({ view: 'config', package: null });
    expect(formatHash({ view: 'config', package: null })).toBe('#/config');
  });

  it('#/environment es el nombre antiguo de la configuración', () => {
    expect(parseHash('#/environment')).toEqual({ view: 'config', package: null });
  });

  it('#/installed no lleva paquete y se escribe igual', () => {
    expect(parseHash('#/installed')).toEqual({ view: 'installed', package: null });
    expect(parseHash('#/installed/otra-cosa')).toEqual({ view: 'installed', package: null });
    expect(formatHash({ view: 'installed', package: 'x' })).toBe('#/installed');
  });

  it('#/library/configs|templates/<nombre>', () => {
    expect(parseHash('#/library')).toEqual({ view: 'library', package: null, library: { kind: 'configs', name: null } });
    expect(parseHash('#/library/templates')).toEqual({ view: 'library', package: null, library: { kind: 'templates', name: null } });
    expect(parseHash('#/library/configs/mi%20config')).toEqual({ view: 'library', package: null, library: { kind: 'configs', name: 'mi config' } });
    expect(parseHash('#/library/otra-cosa').library?.kind).toBe('configs');
    expect(formatHash({ view: 'library', package: 'x' })).toBe('#/library/configs');
    expect(formatHash({ view: 'library', package: null, library: { kind: 'templates', name: 'a b' } })).toBe('#/library/templates/a%20b');
  });

  it('codifica y decodifica el nombre', () => {
    expect(formatHash({ view: 'designer', package: 'a b' })).toBe('#/designer/a%20b');
    expect(parseHash('#/designer/a%20b').package).toBe('a b');
    expect(parseHash('#/designer/%E0%A4%A').package).toBe('%E0%A4%A');
  });
});
