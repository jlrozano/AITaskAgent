// Funciones puras de la biblioteca: textos de los conflictos al combinar y nombre propuesto al importar.
import type { ApplyConfigResultDto, ApplyMode, EnvironmentDto } from '../../api/types';

const KIND_LABEL: Record<string, string> = { provider: 'Proveedor', profile: 'Perfil', mcp: 'Servidor MCP', fallback: 'Fallback', plugin: 'Plugin' };

/** «Proveedor «X»», «Perfil «Y»»…: un conflicto de «Combinar» tal como se lista al usuario. */
export function conflictLabel(conflict: { kind: string; name: string }): string {
  return `${KIND_LABEL[conflict.kind.toLowerCase()] ?? conflict.kind} «${conflict.name}»`;
}

export const MODE_TEXT: Record<ApplyMode, { title: string; detail: string }> = {
  replace: {
    title: 'Reemplazar',
    detail: 'El paquete pasa a tener exactamente la configuración elegida: se pierden sus proveedores, perfiles, almacenes y herramientas actuales.',
  },
  merge: {
    title: 'Combinar',
    detail:
      'Añade los proveedores, perfiles, fallbacks y servidores MCP que falten (sin distinguir mayúsculas). Si ambos tienen uno con el mismo nombre se conserva el del paquete; almacenes, herramientas y perfil por defecto solo se copian si el paquete no los tiene.',
  },
};

/**
 * Variables de entorno `${VAR}` que referencian los campos que pueden llevar una clave (ApiKey de los proveedores y cabeceras
 * y variables de los servidores MCP): lo que habrá que definir para usar una configuración guardada «sin claves». Ordenadas.
 */
export function referencedVariables(config: EnvironmentDto): string[] {
  const names = new Set<string>();
  const scan = (value: string | undefined) => {
    for (const match of value?.matchAll(/\$\{(\w+)\}/g) ?? []) names.add(match[1]!);
  };
  for (const provider of Object.values(config.Providers ?? {})) scan(provider.ApiKey);
  for (const server of config.Mcp ?? []) {
    for (const value of [...Object.values(server.Headers ?? {}), ...Object.values(server.EnvironmentVariables ?? {})]) scan(value);
  }
  return [...names].sort();
}

/** ¿Hay algo que el usuario deba revisar tras aplicar? */
export function needsAttention(result: ApplyConfigResultDto): boolean {
  return result.conflicts.length > 0 || result.reenter.length > 0 || result.warnings.length > 0;
}
