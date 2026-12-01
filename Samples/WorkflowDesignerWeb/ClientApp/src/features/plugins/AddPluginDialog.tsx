// «Añadir plugin…», paso de subida: sube cada `.nupkg` al repositorio local (una petición por archivo, cuerpo crudo), muestra id, versión,
// hash y tamaño de cada uno, si ya estaba, y las dependencias que ningún origen tiene. Subir NO instala ni carga nada: al terminar se ofrece
// instalar uno (encadena con el diálogo de confianza de la vista).
import { useEffect, useMemo, useRef, useState } from 'react';
import type { AddNupkgResultDto } from '../../api/types';
import { Button, Dialog } from '../../shared/ui';
import { usePlugins } from '../../state';
import { formatBytes } from '../settings/settingsModel';
import { shortHash, uploadErrorText } from './pluginModel';

export interface AddPluginDialogProps {
  /** Los `.nupkg` ya elegidos; null = cerrado. */
  files: File[] | null;
  /** Ficheros de la carpeta que no eran `.nupkg` y se ignoraron (solo para decirlo). */
  ignored: number;
  onClose: () => void;
  /** Pide instalar de NuGet uno de los subidos (el repositorio local es un origen), con el hash del archivo subido: lo que se instale debe ser él. */
  onInstall: (id: string, version: string, sha512?: string) => void;
}

type Item = { file: File; status: 'waiting' | 'uploading' | 'done' | 'error'; result?: AddNupkgResultDto; error?: string };

export function AddPluginDialog({ files, ignored, onClose, onInstall }: AddPluginDialogProps) {
  return (
    <Dialog
      open={files !== null}
      title="Añadir plugin"
      onClose={onClose}
      className="pl-add"
      footer={
        <Button variant="primary" onClick={onClose}>
          Cerrar
        </Button>
      }
    >
      {files && <UploadBody key={files.map((f) => `${f.name}:${f.size}`).join('|')} files={files} ignored={ignored} onInstall={onInstall} onClose={onClose} />}
    </Dialog>
  );
}

function UploadBody({ files, ignored, onInstall, onClose }: { files: File[]; ignored: number; onInstall: AddPluginDialogProps['onInstall']; onClose: () => void }) {
  const { addFile, repository, list } = usePlugins();
  // Los orígenes NuGet además del repositorio local: de ellos se descargan al instalar las dependencias que el repositorio no tiene.
  const otherSources = (list?.sources ?? []).filter((s) => s !== list?.repositoryDirectory);
  // Ya instalado y cargado en esa misma versión: no hay nada que instalar (el paquete se queda en el repositorio).
  const isInstalled = (id: string, version: string) =>
    (list?.plugins ?? []).some((p) => p.origin === 'nuget' && p.id.toLowerCase() === id.toLowerCase() && p.version === version && p.state === 'loaded');
  const [items, setItems] = useState<Item[]>(() => files.map((file) => ({ file, status: 'waiting' })));
  const [finished, setFinished] = useState(false);
  const started = useRef(false);

  useEffect(() => {
    // En StrictMode el efecto corre dos veces: la subida es de una sola vez.
    if (started.current) return;
    started.current = true;
    let alive = true;
    void (async () => {
      for (let i = 0; i < files.length; i++) {
        if (!alive) return;
        setItems((all) => all.map((it, j) => (j === i ? { ...it, status: 'uploading' } : it)));
        try {
          const result = await addFile(files[i]!);
          setItems((all) => all.map((it, j) => (j === i ? { ...it, status: 'done', result } : it)));
        } catch (e) {
          setItems((all) => all.map((it, j) => (j === i ? { ...it, status: 'error', error: uploadErrorText(e) } : it)));
        }
      }
      if (alive) setFinished(true);
    })();
    return () => {
      // Cerrar el diálogo corta lo que falta por subir (lo ya subido se queda en el repositorio).
      alive = false;
    };
  }, [files, addFile]);

  const done = useMemo(() => items.filter((i) => i.status === 'done'), [items]);
  const failed = items.filter((i) => i.status === 'error');
  const handled = done.length + failed.length;

  // Una dependencia está resuelta si el servidor la tenía en el repositorio, o si otro archivo de este lote (o el repositorio, ya refrescado) la trae.
  const missing = useMemo(() => {
    const have = new Set([...done.map((d) => d.result!.id), ...(repository?.packages ?? []).map((p) => p.id)].map((id) => id.toLowerCase()));
    const found = new Map<string, { id: string; range: string; neededBy: string[] }>();
    for (const item of done) {
      for (const dep of item.result!.dependencies) {
        if (dep.availableIn || have.has(dep.id.toLowerCase())) continue;
        const entry = found.get(dep.id.toLowerCase()) ?? { id: dep.id, range: dep.range, neededBy: [] };
        entry.neededBy.push(item.result!.id);
        found.set(dep.id.toLowerCase(), entry);
      }
    }
    return [...found.values()];
  }, [done, repository]);

  return (
    <div className="pl-add__body">
      <p className="muted" role="status">
        {finished ? `Subida terminada: ${done.length} de ${items.length} en el repositorio local` : `Subiendo ${Math.min(handled + 1, items.length)} de ${items.length}…`}
        {failed.length > 0 ? ` · ${failed.length} con error` : ''}.
      </p>
      {ignored > 0 && <p className="muted">{ignored} fichero(s) de la carpeta no son .nupkg y se ignoraron.</p>}
      <progress className="pl-add__progress" max={items.length} value={handled} aria-label="Progreso de la subida" />
      <ul className="pl-add__list" aria-label="Archivos subidos">
        {items.map(({ file, status, result, error }) => (
          <li key={`${file.name}:${file.size}`} data-status={status}>
            <span className="pl-add__file">
              <strong>{result ? `${result.id} ${result.version}` : file.name}</strong>
              {result && <span className="muted"> {file.name}</span>}
            </span>
            {status === 'waiting' && <span className="muted">En cola</span>}
            {status === 'uploading' && <span className="muted">Subiendo…</span>}
            {status === 'done' && result && (
              <>
                <span className="muted">
                  {formatBytes(result.size)} · <code title={result.sha512}>{shortHash(result.sha512)}</code>
                </span>
                {result.alreadyPresent && (
                  <span className="pl-badge" title="El repositorio ya tenía exactamente estos bytes: no se cambió nada">
                    Ya estaba
                  </span>
                )}
                {result.dependencies.length > 0 && (
                  <span className="muted">
                    Depende de {result.dependencies.map((d) => `${d.id} ${d.range}`).join(', ')}
                  </span>
                )}
              </>
            )}
            {status === 'error' && (
              <span className="pl-add__error" role="alert">
                {error}
              </span>
            )}
          </li>
        ))}
      </ul>

      {missing.length > 0 && (
        <div className="pl-warning" role="alert" aria-label="Dependencias sin resolver">
          {otherSources.length > 0 ? (
            <>
              <strong>No están en el repositorio local:</strong> al instalar se buscarán y descargarán de los orígenes NuGet configurados (
              {otherSources.join(', ')}). Si ninguno las tiene, la instalación fallará con «no se encontró»: configura un origen NuGet que las
              tenga o sube también esos .nupkg.
            </>
          ) : (
            <>
              <strong>Sube también estos .nupkg</strong> o configura un origen NuGet que los tenga (Ajustes → Orígenes NuGet): ningún origen tiene
              estas dependencias y la instalación fallaría con «no se encontró».
            </>
          )}
          <ul>
            {missing.map((m) => (
              <li key={m.id}>
                <code>
                  {m.id} {m.range}
                </code>{' '}
                <span className="muted">(la pide {m.neededBy.join(', ')})</span>
              </li>
            ))}
          </ul>
        </div>
      )}

      {finished && done.length > 0 && (
        <section aria-label="Instalar" className="pl-add__install">
          <h3>Instalar</h3>
          <p className="muted">Subir no instala nada. Elige qué instalar: se te mostrará qué carga y tendrás que confiar en ello.</p>
          <ul className="pl-add__list">
            {done.map(({ result }) => (
              <li key={`${result!.id}@${result!.version}`}>
                <span className="pl-add__file">
                  <strong>{result!.id}</strong> {result!.version}
                </span>
                {isInstalled(result!.id, result!.version) ? (
                  <span className="pl-badge pl-badge--ok" title="Está instalado y cargado en esta misma versión">
                    Ya instalado
                  </span>
                ) : (
                  <Button
                    size="sm"
                    variant="primary"
                    aria-label={`Instalar ${result!.id} ${result!.version}`}
                    onClick={() => {
                      onClose();
                      onInstall(result!.id, result!.version, result!.sha512);
                    }}
                  >
                    Instalar…
                  </Button>
                )}
              </li>
            ))}
          </ul>
        </section>
      )}
    </div>
  );
}
