// Mapeo y validación de las secciones Storage, FileTools y Mcp del entorno (contrato §10.1).
import { describe, expect, it } from 'vitest';
import { mockEnvironment } from '../../../api/mockData';
import type { EnvironmentDto } from '../../../api/types';
import { maskTypedSecrets, normalizeApiKeys } from './apiKey';
import { addMcpServer, removeMcpServer, updateMcpServer } from './environmentOps';
import { fingerprint, fromWire, toWire } from './environmentMapping';
import { hasErrors, validateEnvironment } from './environmentValidation';

const base = (extra: Partial<EnvironmentDto> = {}): EnvironmentDto =>
  ({ Providers: { P: { ServiceType: 'openai', BaseUrl: 'u', ApiKey: '${K}' } }, Profiles: { R: { Provider: 'P', Model: 'm' } }, DefaultProfile: 'R', ...extra }) as EnvironmentDto;
const codes = (dto: EnvironmentDto) => validateEnvironment(fromWire(dto)).map((i) => i.code);

describe('mapeo de Storage, FileTools y Mcp', () => {
  it('el mock completo vuelve igual (ida y vuelta), con los secretos como centinela', () => {
    const wire = toWire(fromWire(mockEnvironment));
    expect(wire.Storage).toEqual({ Context: { Type: 'file', Directory: 'runs/context' }, Conversation: { Type: 'memory' } });
    expect(wire.FileTools).toEqual({ Enabled: true, AdditionalAllowedDirectories: ['${HOME}/docs'] });
    expect(wire.Mcp![0]).toMatchObject({ Name: 'docs', TransportType: 'Stdio', Command: 'npx', EnvironmentVariables: { DOCS_TOKEN: '********', REGION: '${DOCS_REGION}' } });
  });

  it('el modelo usa nombres propios y por defecto: memoria, FileTools activado, sin servidores', () => {
    const model = fromWire(base());
    expect(model.storage).toMatchObject({ context: { type: 'memory', directory: '' }, conversation: { type: 'memory' } });
    expect(model.fileTools).toMatchObject({ enabled: true, rootDirectory: '', additionalDirectories: [] });
    expect(model.mcp).toEqual([]);
    expect(toWire(model)).toEqual(base());
  });

  it('lee el tipo sin distinguir mayúsculas y no escribe Directory con memoria', () => {
    const model = fromWire(base({ Storage: { Context: { Type: 'File', Directory: 'ctx' }, Conversation: { Type: 'yaml', Directory: 'conv' } } }));
    expect(model.storage.context.type).toBe('file');
    const wire = toWire({ ...model, storage: { ...model.storage, context: { ...model.storage.context, type: 'memory' } } });
    expect(wire.Storage!.Context).toEqual({ Type: 'memory' });
    expect(wire.Storage!.Conversation).toEqual({ Type: 'yaml', Directory: 'conv' });
  });

  it('conserva las claves desconocidas de cada sección', () => {
    const dto = base({
      Storage: { Context: { Type: 'file', Directory: 'c', Keep: 1 } as never, Conversation: { Type: 'memory' }, Other: true } as never,
      FileTools: { Enabled: true, RootDirectory: 'r', Extra: 'x' } as never,
      Mcp: [{ Name: 'a', TransportType: 'Stdio', Command: 'c', Custom: 7 } as never],
    });
    const wire = toWire(fromWire(dto));
    expect(wire.Storage).toMatchObject({ Other: true, Context: { Keep: 1 } });
    expect(wire.FileTools).toMatchObject({ Extra: 'x', RootDirectory: 'r' });
    expect(wire.Mcp![0]).toMatchObject({ Custom: 7 });
  });

  it('un valor MCP que no es referencia nunca se conserva: queda el centinela; tras teclear, la huella cambia', () => {
    const dto = base({ Mcp: [{ Name: 'a', TransportType: 'Stdio', Command: 'c', EnvironmentVariables: { T: 'sk-fuga', R: '${V}' } }] });
    const model = fromWire(dto);
    expect(JSON.stringify(model)).not.toContain('sk-fuga');
    expect(model.mcp[0]!.environment.map((r) => [r.key, r.value, r.masked])).toEqual([['T', '********', true], ['R', '${V}', false]]);
    expect(toWire(model).Mcp![0]!.EnvironmentVariables).toEqual({ T: '********', R: '${V}' });
    const typed = updateMcpServer(model, model.mcp[0]!.uid, { environment: [{ ...model.mcp[0]!.environment[0]!, value: 'nuevo', masked: false }, model.mcp[0]!.environment[1]!] });
    expect(fingerprint(typed)).not.toBe(fingerprint(model));
  });

  it('tras guardar, los secretos MCP tecleados pasan a «guardado» y se recortan los espacios', () => {
    const model = fromWire(base({ Mcp: [{ Name: 'a', TransportType: 'StreamableHttp', Url: 'u', Headers: { Authorization: '********' } }] }));
    const server = model.mcp[0]!;
    const typed = updateMcpServer(model, server.uid, { headers: [{ ...server.headers[0]!, value: '  Bearer x  ', masked: false }] });
    const normalized = normalizeApiKeys(typed);
    expect(normalized.mcp[0]!.headers[0]!.value).toBe('Bearer x');
    const masked = maskTypedSecrets(normalized);
    expect(masked.mcp[0]!.headers[0]).toMatchObject({ value: '********', masked: true });
  });

  it('altas y bajas de servidores MCP con nombre único', () => {
    const first = addMcpServer(fromWire(base()));
    const second = addMcpServer(first.model);
    expect(second.model.mcp.map((s) => s.name)).toEqual(['server', 'server2']);
    expect(removeMcpServer(second.model, first.uid).mcp.map((s) => s.name)).toEqual(['server2']);
  });
});

describe('validación de Storage y Mcp', () => {
  it('memoria no pide carpeta; file y yaml sí', () => {
    expect(codes(base())).toEqual([]);
    expect(codes(base({ Storage: { Context: { Type: 'file' }, Conversation: { Type: 'yaml', Directory: 'c' } } }))).toEqual(['storage-directory-missing']);
    expect(codes(base({ Storage: { Context: { Type: 'file', Directory: 'c' }, Conversation: { Type: 'file', Directory: '  ' } } }))).toEqual(['storage-directory-missing']);
  });

  it('el contexto no admite yaml', () => {
    expect(codes(base({ Storage: { Context: { Type: 'yaml', Directory: 'c' } } }))).toContain('storage-type-invalid');
  });

  it('MCP: nombre obligatorio y único, transporte válido y su campo obligatorio', () => {
    expect(codes(base({ Mcp: [{ Name: '', TransportType: 'Stdio', Command: 'c' }] }))).toContain('mcp-name-empty');
    expect(codes(base({ Mcp: [{ Name: 'a', TransportType: 'Stdio', Command: 'c' }, { Name: 'A', TransportType: 'Stdio', Command: 'c' }] }))).toContain('mcp-name-duplicate');
    expect(codes(base({ Mcp: [{ Name: 'a', TransportType: 'Carrier', Command: 'c' }] }))).toContain('mcp-transport-invalid');
    expect(codes(base({ Mcp: [{ Name: 'a', TransportType: 'Stdio' }] }))).toContain('mcp-command-missing');
    expect(codes(base({ Mcp: [{ Name: 'a', TransportType: 'Sse' }] }))).toContain('mcp-url-missing');
    expect(codes(base({ Mcp: [{ Name: 'a', TransportType: 'Sse', Url: 'https://x' }] }))).toEqual([]);
  });

  it('MCP: nombres de variable vacíos o repetidos y timeout no positivo', () => {
    const dto = base({ Mcp: [{ Name: 'a', TransportType: 'Stdio', Command: 'c', TimeoutSeconds: 0, EnvironmentVariables: { '': 'x' } }] });
    expect(codes(dto)).toEqual(expect.arrayContaining(['number-invalid', 'option-key-invalid']));
  });

  it('más de un servidor MCP es un aviso (no bloquea el guardado)', () => {
    const issues = validateEnvironment(fromWire(base({ Mcp: [{ Name: 'a', TransportType: 'Stdio', Command: 'c' }, { Name: 'b', TransportType: 'Stdio', Command: 'c' }] })));
    const warning = issues.find((i) => i.code === 'mcp-multiple');
    expect(warning).toMatchObject({ severity: 'warning', message: expect.stringContaining('solo usa el primero') });
    expect(hasErrors(issues)).toBe(false);
  });
});
