// El repositorio local de `.nupkg` (`GET /plugins/repo`): lo que se subió con «Añadir plugin…». Es siempre un origen de los plugins; quitar de
// aquí no toca lo que ya está instalado.
import { useState } from 'react';
import type { NupkgPackageDto } from '../../api/types';
import { Button, ConfirmDialog, useToast } from '../../shared/ui';
import { errorMessage, usePlugins } from '../../state';
import { formatBytes } from '../settings/settingsModel';
import { problemLine, shortHash } from './pluginModel';

export function RepositoryList({ onInstall }: { onInstall: (id: string, version: string) => void }) {
  const { repository, removeFromRepository } = usePlugins();
  const { show } = useToast();
  const [removing, setRemoving] = useState<NupkgPackageDto | null>(null);
  const [error, setError] = useState<string | null>(null);
  if (!repository) return null;

  async function confirmRemove() {
    const target = removing;
    if (!target) return;
    setRemoving(null);
    try {
      await removeFromRepository(target.id, target.version);
      setError(null);
      show(`«${target.id} ${target.version}» quitado del repositorio.`, 'success');
    } catch (e) {
      setError(errorMessage(e));
    }
  }

  return (
    <section className="pl-section-block" aria-label="Repositorio local">
      <h3>Repositorio local de .nupkg ({repository.packages.length})</h3>
      <p className="muted">
        Carpeta <code>{repository.directory}</code>. Es siempre un origen de los plugins: lo que subes con «Añadir plugin…» se instala desde aquí sin red.
      </p>
      {error && <p role="alert">{error}</p>}
      {repository.problems.length > 0 && (
        <ul className="pl-problems" aria-label="Archivos no válidos del repositorio">
          {repository.problems.map((p, i) => (
            <li key={`${p.code}:${i}`}>{problemLine(p)}</li>
          ))}
        </ul>
      )}
      {repository.packages.length === 0 ? (
        <p className="muted">No hay ningún .nupkg en el repositorio.</p>
      ) : (
        <ul className="pl-repo" aria-label="Paquetes del repositorio">
          {repository.packages.map((p) => (
            <li key={`${p.id}@${p.version}`} className="pl-repo__item" aria-label={`Paquete ${p.id} ${p.version}`}>
              <span className="pl-repo__main">
                <strong>{p.id}</strong> {p.version}
                <span className="muted">
                  {' · '}
                  {formatBytes(p.size)}
                  {' · '}
                  <code title={p.sha512}>{shortHash(p.sha512)}</code>
                </span>
                {p.dependencies.length > 0 && (
                  <span className="muted pl-repo__deps">
                    Depende de {p.dependencies.map((d) => `${d.id} ${d.range}${d.availableIn ? '' : ' (no está en el repositorio)'}`).join(', ')}
                  </span>
                )}
              </span>
              <Button size="sm" onClick={() => onInstall(p.id, p.version)} aria-label={`Instalar ${p.id} ${p.version}`}>
                Instalar…
              </Button>
              <Button size="sm" variant="danger" onClick={() => setRemoving(p)} aria-label={`Quitar ${p.id} ${p.version} del repositorio`}>
                Quitar
              </Button>
            </li>
          ))}
        </ul>
      )}
      <ConfirmDialog open={removing !== null} title="Quitar del repositorio" confirmLabel="Quitar" danger onConfirm={() => void confirmRemove()} onClose={() => setRemoving(null)}>
        <p>
          Se quita <strong>{removing?.id}</strong> {removing?.version} del repositorio local.
        </p>
        <p className="muted">No toca lo que ya está instalado: solo deja de poder instalarse desde aquí.</p>
      </ConfirmDialog>
    </section>
  );
}
