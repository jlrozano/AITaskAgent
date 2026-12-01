// Botón «Añadir plugin…» (spec §5): un menú con «Archivo(s) .nupkg…» y «Carpeta…» que sube lo elegido al repositorio local. Lo usan la vista
// «Plugins instalados» y Ajustes → Orígenes NuGet; quien lo monta decide qué pasa al pedir instalar uno de los subidos.
import { useEffect, useId, useRef, useState, type ChangeEvent } from 'react';
import { Button } from '../../shared/ui';
import { AddPluginDialog } from './AddPluginDialog';
import { MAX_NUPKG_FILES, pickNupkgs } from './pluginModel';

export interface AddPluginButtonProps {
  onInstall: (id: string, version: string, sha512?: string) => void;
  size?: 'sm' | 'md';
}

interface Batch {
  files: File[];
  ignored: number;
}

export function AddPluginButton({ onInstall, size = 'md' }: AddPluginButtonProps) {
  const [open, setOpen] = useState(false);
  const [batch, setBatch] = useState<Batch | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const root = useRef<HTMLDivElement>(null);
  const fileInput = useRef<HTMLInputElement>(null);
  const folderInput = useRef<HTMLInputElement>(null);
  const menuId = useId();

  useEffect(() => {
    if (!open) return;
    const onPointer = (event: MouseEvent) => {
      if (root.current && !root.current.contains(event.target as Node)) setOpen(false);
    };
    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'Escape') setOpen(false);
    };
    document.addEventListener('mousedown', onPointer);
    document.addEventListener('keydown', onKey);
    return () => {
      document.removeEventListener('mousedown', onPointer);
      document.removeEventListener('keydown', onKey);
    };
  }, [open]);

  const choose = (event: ChangeEvent<HTMLInputElement>, fromFolder: boolean) => {
    const picked = pickNupkgs(Array.from(event.target.files ?? []));
    // Permite volver a elegir lo mismo después.
    event.target.value = '';
    setProblem(null);
    if (picked.tooMany) setProblem(`La carpeta tiene ${picked.files.length} archivos .nupkg: el tope es ${MAX_NUPKG_FILES} por importación. Elige una carpeta más pequeña.`);
    else if (picked.files.length === 0) setProblem(fromFolder ? 'La carpeta no contiene ningún archivo .nupkg.' : 'No has elegido ningún archivo .nupkg.');
    else setBatch({ files: picked.files, ignored: picked.ignored });
  };

  return (
    <div className="pl-add-button" ref={root}>
      <Button size={size} aria-haspopup="menu" aria-expanded={open} aria-controls={open ? menuId : undefined} onClick={() => setOpen((o) => !o)}>
        Añadir plugin… ▾
      </Button>
      {open && (
        <ul id={menuId} role="menu" aria-label="Añadir plugin" className="pl-menu">
          <li role="none">
            <button
              type="button"
              role="menuitem"
              className="pl-menu__item"
              onClick={() => {
                setOpen(false);
                fileInput.current?.click();
              }}
            >
              Archivo(s) .nupkg…
            </button>
          </li>
          <li role="none">
            <button
              type="button"
              role="menuitem"
              className="pl-menu__item"
              onClick={() => {
                setOpen(false);
                folderInput.current?.click();
              }}
            >
              Carpeta…
            </button>
          </li>
        </ul>
      )}
      <input ref={fileInput} type="file" multiple accept=".nupkg" hidden aria-label="Archivos .nupkg" data-testid="nupkg-files" onChange={(e) => choose(e, false)} />
      <input
        ref={folderInput}
        type="file"
        multiple
        hidden
        aria-label="Carpeta con archivos .nupkg"
        data-testid="nupkg-folder"
        // `webkitdirectory` no está en los tipos de React: se pasa como atributo sin tipar.
        {...({ webkitdirectory: '', directory: '' } as Record<string, string>)}
        onChange={(e) => choose(e, true)}
      />
      {problem && (
        <p className="pl-add-button__problem" role="alert">
          {problem}
        </p>
      )}
      <AddPluginDialog files={batch?.files ?? null} ignored={batch?.ignored ?? 0} onClose={() => setBatch(null)} onInstall={onInstall} />
    </div>
  );
}
