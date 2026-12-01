import { describe, expect, it } from 'vitest';
import { formatUpdatedAt, validatePackageName } from './packageNames';

describe('validatePackageName', () => {
  it('acepta [A-Za-z0-9._-]+ no repetidos', () => {
    expect(validatePackageName('mi-flujo_1.v2', [])).toBeNull();
  });

  it('rechaza vacío, caracteres raros, «..», nombres muy largos y repetidos (sin distinguir mayúsculas)', () => {
    expect(validatePackageName('', [])).toMatch(/nombre/);
    expect(validatePackageName('mal nombre', [])).toMatch(/solo letras/);
    expect(validatePackageName('a/b', [])).not.toBeNull();
    expect(validatePackageName('..', [])).not.toBeNull();
    expect(validatePackageName('a'.repeat(101), [])).toMatch(/100/);
    expect(validatePackageName('Mi-Flujo', ['mi-flujo'])).toMatch(/Ya existe/);
  });
});

describe('formatUpdatedAt', () => {
  it('formatea una fecha ISO y deja intacto lo que no lo es', () => {
    expect(formatUpdatedAt('2026-10-01T10:30:00Z')).toMatch(/2026/);
    expect(formatUpdatedAt('ayer')).toBe('ayer');
  });
});
