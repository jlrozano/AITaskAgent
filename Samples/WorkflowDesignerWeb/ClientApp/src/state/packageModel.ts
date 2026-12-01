// Funciones puras sobre paquetes: nombre propuesto al importar un zip y resumen de lo que un paquete ajeno puede hacer
// (comandos MCP, URLs y carpetas) para el diálogo de confianza (especificación §8).
import type { TrustCSharpCodeDto, TrustDto, TrustExecDto, TrustNugetDto, TrustPluginDto, TrustScriptsDto } from '../api/types';
import { isValidResourceName } from '../domain';

/** Nombre de paquete propuesto para un zip: el del fichero sin extensión, con lo no admitido pasado a «-». */
export function importNameFor(fileName: string): string {
  const base = fileName.replace(/\.zip$/i, '').replace(/[^A-Za-z0-9._-]+/g, '-').replace(/\.{2,}/g, '.').replace(/^[-.]+|[-.]+$/g, '');
  const name = base.slice(0, 100);
  return isValidResourceName(name) ? name : 'paquete-importado';
}

export interface TrustSummary {
  /** Procesos que el servidor arrancaría con el usuario del backend. */
  commands: { server: string; command: string }[];
  /** Servidores MCP remotos. */
  urls: { server: string; url: string; transport: string }[];
  /** Carpetas a las que FileTools daría lectura y escritura (la raíz, si la hay, y las añadidas). */
  folders: string[];
  /** Programas externos que ejecutarían sus `ExecStep` (con el usuario del backend). */
  exec: TrustExecDto[];
  /** El C# que ejecutaría en el proceso del backend: el código de cada `CSharpStep` y `csharp/shared.cs`. */
  csharp: { steps: TrustCSharpCodeDto[]; shared: TrustCSharpCodeDto | null };
  /** Los paquetes NuGet que cargaría esa unidad (los del lock con su hash, o los declarados si no está restaurado). */
  nuget: TrustNugetDto[];
  /** Los plugins cuyos steps usa el paquete: su código corre en el proceso del backend (§25.9). */
  plugins: TrustPluginDto[];
  /** El JavaScript del paquete: sus librerías (sandbox) y las funciones del host que pide, con si este host se las daría (§18.4). */
  scripts: TrustScriptsDto;
}

/** Qué puede hacer la configuración de un paquete: arrancar procesos (MCP Stdio), llamar a URLs y tocar carpetas. */
export function trustSummary(trust: TrustDto | null | undefined): TrustSummary {
  const commands: TrustSummary['commands'] = [];
  const urls: TrustSummary['urls'] = [];
  for (const server of trust?.mcp ?? []) {
    const name = server.name.trim() || '(sin nombre)';
    if (server.transportType === 'Stdio') commands.push({ server: name, command: [server.command ?? '', ...(server.arguments ?? [])].join(' ').trim() });
    else urls.push({ server: name, url: server.url ?? '', transport: server.transportType });
  }
  const root = trust?.fileToolsRoot?.trim();
  const folders = [...(root ? [root] : []), ...(trust?.fileToolsDirectories ?? [])];
  return { commands, urls, folders, exec: trust?.exec ?? [], csharp: { steps: trust?.csharp?.steps ?? [], shared: trust?.csharp?.shared ?? null }, nuget: trust?.nuget ?? [], plugins: trust?.plugins ?? [], scripts: trust?.scripts ?? { libraries: [], hostFunctions: [] } };
}

/** El resumen no declara nada que arranque procesos, ejecute comandos, llame fuera o toque carpetas. */
export function isTrustSummaryEmpty(summary: TrustSummary): boolean {
  return (
    summary.commands.length === 0 &&
    summary.urls.length === 0 &&
    summary.folders.length === 0 &&
    summary.exec.length === 0 &&
    summary.csharp.steps.length === 0 &&
    summary.csharp.shared === null &&
    summary.nuget.length === 0 &&
    summary.plugins.length === 0 &&
    summary.scripts.hostFunctions.length === 0
  );
}
