import { describe, expect, it } from 'vitest';
import type { EnvironmentDto } from '../../../api/types';
import { fromWire } from './environmentMapping';
import { hasErrors, validateEnvironment } from './environmentValidation';

const base = (): EnvironmentDto =>
  ({
    DefaultProfile: 'R',
    Providers: { P: { ServiceType: 'openai', BaseUrl: 'https://x.test', ApiKey: '${K}', Models: [{ Name: 'm1' }] } },
    Profiles: { R: { Provider: 'P', Model: 'm1' } },
  }) as unknown as EnvironmentDto;
const issuesOf = (dto: EnvironmentDto) => validateEnvironment(fromWire(dto));
const codes = (dto: EnvironmentDto) => issuesOf(dto).map((i) => i.code);

describe('validateEnvironment', () => {
  it('un entorno coherente no tiene incidencias', () => {
    expect(issuesOf(base())).toEqual([]);
  });

  it('perfil → proveedor: el proveedor debe existir (sin distinguir mayúsculas)', () => {
    const dto = base();
    dto.Profiles.R!.Provider = 'Ghost';
    expect(codes(dto)).toContain('provider-unknown');
    dto.Profiles.R!.Provider = 'p';
    expect(codes(dto)).not.toContain('provider-unknown');
    dto.Profiles.R!.Provider = '';
    expect(codes(dto)).toContain('provider-missing');
  });

  it('proveedor → modelo: si el proveedor declara modelos, el del perfil debe ser uno de ellos', () => {
    const dto = base();
    dto.Profiles.R!.Model = 'nope';
    expect(issuesOf(dto).find((i) => i.code === 'model-unknown')?.field).toBe('model');
    dto.Profiles.R!.Model = '';
    expect(codes(dto)).toContain('model-missing');
  });

  it('sin modelos declarados basta con que el perfil tenga un nombre de modelo', () => {
    const dto = base();
    delete (dto.Providers.P as { Models?: unknown }).Models;
    dto.Profiles.R!.Model = 'cualquiera';
    expect(codes(dto)).toEqual([]);
  });

  it('comprueba también los fallbacks del perfil y los globales', () => {
    const dto = base();
    dto.Profiles.R!.Fallbacks = [{ Provider: 'Ghost', Model: 'x' }];
    dto.FallbackProviders = [{ Provider: 'P', Model: 'zzz' }];
    const issues = issuesOf(dto);
    expect(issues.find((i) => i.field === 'fallbacks.0.provider')?.code).toBe('provider-unknown');
    expect(issues.find((i) => i.uid === null && i.field === 'fallbackProviders.0.model')?.code).toBe('model-unknown');
  });

  it('DefaultProfile inexistente es error; sin DefaultProfile solo avisa', () => {
    const dto = base();
    dto.DefaultProfile = 'Otro';
    expect(codes(dto)).toContain('default-profile-unknown');
    delete dto.DefaultProfile;
    const issues = issuesOf(dto);
    expect(issues.find((i) => i.code === 'default-profile-unset')?.severity).toBe('warning');
    expect(hasErrors(issues)).toBe(false);
  });

  it('una configuración sin perfiles con DefaultProfile (la de un paquete nuevo) no impide guardar: es un aviso', () => {
    const dto = { DefaultProfile: 'default', Providers: { P: { ServiceType: 'openai', BaseUrl: 'https://x.test', Models: [{ Name: 'm1' }] } }, Profiles: {} } as unknown as EnvironmentDto;
    const issues = issuesOf(dto);
    expect(issues.find((i) => i.code === 'default-profile-unknown')?.severity).toBe('warning');
    expect(hasErrors(issues)).toBe(false);
  });

  it('nombres duplicados, BaseUrl obligatoria, modelos repetidos y números inválidos', () => {
    const dto = base();
    dto.Providers.p = { ServiceType: 'openai', BaseUrl: '' };
    (dto.Providers.P as unknown as { Models: unknown }).Models = [{ Name: 'm1' }, { Name: 'M1', InputPricePerMillion: -1 }];
    dto.Profiles.R!.Inference = { Temperature: -1, MaxTokens: 1.5 };
    expect(codes(dto)).toEqual(expect.arrayContaining(['name-duplicate', 'base-url-missing', 'model-name-duplicate', 'number-invalid']));
    expect(issuesOf(dto).filter((i) => i.code === 'number-invalid').map((i) => i.field)).toEqual(
      expect.arrayContaining(['models.1.inputPrice', 'inference.temperature', 'inference.maxTokens']),
    );
  });
});
