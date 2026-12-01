import type { PluginListDto, PluginRootDto } from '../../api/types';
import { useCatalog } from '../../state';
import { SCOPE_TEXT } from './pluginModel';

/** La raíz `<workspace>/extensions` de la época de las extensiones: se detecta, pero con aviso (`legacy-manifest`). */
const LEGACY_ROOT_TEXT = 'raíz heredada «extensions» (legada, detectada con aviso)';

/** Dónde se instalan los plugins (rutas calculadas por el backend) y cómo se instala el de CodebaseAnalysis. */
export function WhereInstalled({ list }: { list: PluginListDto | null }) {
  const { loading } = useCatalog();
  const roots: PluginRootDto[] = list?.roots ?? [];
  const workspaceRoot = roots.find((r) => r.origin === 'workspace' && !r.legacy) ?? roots[0];
  const separator = workspaceRoot?.path.includes('\\') ? '\\' : '/';
  const target = workspaceRoot ? `${workspaceRoot.path}${separator}CodebaseAnalysis` : '<workspace>/plugins/CodebaseAnalysis';
  const hasCodebaseAnalysis = list?.plugins.some((p) => p.id === 'CodebaseAnalysis') ?? false;
  return (
    <section className="pl-section-block pl-where" aria-label="Dónde se instalan">
      <h3>Dónde se instalan</h3>
      <p className="muted">
        Los plugins son globales del workspace: no pertenecen a ningún paquete de workflow, así que se ven aunque no haya ninguno abierto, y sus steps salen en la paleta de
        todos.
      </p>
      <h4>Plugins de carpeta (una carpeta con su DLL, y opcionalmente plugin.json)</h4>
      {roots.length === 0 && !loading && <p className="muted">El backend no busca plugins en ninguna carpeta (la detección automática está apagada).</p>}
      <ul aria-label="Carpetas de plugins">
        {roots.map((r) => (
          <li key={r.path}>
            <code>{r.path}</code>{' '}
            <span className="muted">
              — {r.legacy ? LEGACY_ROOT_TEXT : SCOPE_TEXT[r.origin]}
              {r.exists ? '' : '; no existe todavía'}
            </span>
          </li>
        ))}
      </ul>
      <p>
        {hasCodebaseAnalysis ? 'Para actualizar el plugin de CodebaseAnalysis' : 'Para instalar el plugin de CodebaseAnalysis'}:{' '}
        <code>dotnet publish Samples/CodebaseAnalysis.Designer -c Release -o &quot;{target}&quot;</code>, pulsa «Buscar de nuevo en las carpetas» y aprueba el plugin (no hace falta
        reiniciar el backend).
      </p>
      <h4>Plugins de NuGet y repositorio local</h4>
      {list ? (
        <ul aria-label="Carpetas de NuGet">
          <li>
            Registro y bloqueos en <code>{list.installDirectory}</code>
          </li>
          <li>
            Se cargan desde la caché NuGet <code>{list.cacheDirectory}</code>
          </li>
          <li>
            Repositorio local de .nupkg <code>{list.repositoryDirectory}</code> <span className="muted">(siempre es un origen, el primero)</span>
          </li>
        </ul>
      ) : (
        <p className="muted">El backend no informa de las carpetas de los plugins de NuGet.</p>
      )}
    </section>
  );
}
