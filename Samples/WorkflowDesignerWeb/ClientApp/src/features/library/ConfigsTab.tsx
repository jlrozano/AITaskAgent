// Pestaña «Configuraciones» de la biblioteca (RF-14): lista, editor (el mismo de Configuración), importar, exportar,
// renombrar y borrar. Todo es por copia: nada de esto toca un paquete.
import { useRef, useState } from 'react';
import { MAX_PACKAGE_BYTES } from '../../api/client';
import type { LibraryItemDto, SecretsMode } from '../../api/types';
import { validateName } from '../../domain';
import { downloadBlob } from '../../shared/download';
import { formatUpdatedAt } from '../../shared/format';
import { confirmLeave } from '../../shared/hooks/useLeaveGuard';
import { Button, ConfirmDialog, NameDialog, VariablesDialog, useToast } from '../../shared/ui';
import { errorMessage, importNameFor, useApi, useLibraryConfigs } from '../../state';
import { LibraryConfigEditor, type ConfigPanel } from './LibraryConfigEditor';

type Dialog = { kind: 'rename' } | { kind: 'delete' } | { kind: 'import'; file: File } | { kind: 'variables'; names: string[] };

export interface ConfigsTabProps {
  /** El editor de configuración de la app. */
  ConfigPanel: ConfigPanel;
  /** Configuración elegida en la URL (null = ninguna). */
  name: string | null;
  /** Cambia la elegida; `force` no consulta los avisos de cambios pendientes (tras renombrar o borrar). */
  onSelect: (name: string | null, options?: { force?: boolean }) => void;
}

export function ConfigsTab({ ConfigPanel, name, onSelect }: ConfigsTabProps) {
  const api = useApi();
  const { show } = useToast();
  const { items, loading, error, reload } = useLibraryConfigs();
  const [dialog, setDialog] = useState<Dialog | null>(null);
  const picker = useRef<HTMLInputElement>(null);
  const selected = items.find((i) => i.name === name) ?? null;
  const names = items.map((i) => i.name);
  const fail = (e: unknown) => show(errorMessage(e), 'error');
  const close = () => setDialog(null);

  const exportItem = (secrets: SecretsMode) => {
    if (!selected) return;
    api.exportLibraryItem('configs', selected.name, secrets).then(({ blob, fileName, requiredVariables }) => {
      if (!downloadBlob(fileName, blob)) return show('No se pudo descargar.', 'error');
      if (requiredVariables.length > 0) setDialog({ kind: 'variables', names: requiredVariables });
    }, fail);
  };

  const rename = (newName: string) => {
    if (!selected) return;
    close();
    api.renameLibraryItem('configs', selected.name, newName).then(async () => {
      await reload();
      onSelect(newName, { force: true });
      show(`Renombrada a «${newName}».`, 'success');
    }, fail);
  };

  const remove = () => {
    if (!selected) return;
    close();
    const old = selected.name;
    api.deleteLibraryConfig(old).then(async () => {
      await reload();
      onSelect(null, { force: true });
      show(`«${old}» borrada de la biblioteca. Los paquetes no cambian.`, 'success');
    }, fail);
  };

  const importZip = (file: File, importName: string) => {
    close();
    if (file.size > MAX_PACKAGE_BYTES) return show('El zip supera el límite de 20 MiB.', 'error');
    api.importLibraryItem('configs', file, importName).then(async () => {
      await reload();
      onSelect(importName);
      show(`«${importName}» importada.`, 'success');
    }, fail);
  };

  // Renombrar y borrar descartan el borrador abierto del editor: se avisa antes.
  const guarded = (next: Dialog) => confirmLeave() && setDialog(next);

  return (
    <div className="lib-split">
      <aside className="lib-list" aria-label="Configuraciones de la biblioteca">
        <div className="lib-list__tools">
          <Button size="sm" onClick={() => picker.current?.click()}>
            Importar .zip…
          </Button>
          <input
            ref={picker}
            type="file"
            accept=".zip,application/zip"
            className="visually-hidden"
            tabIndex={-1}
            aria-label="Elegir una configuración .zip"
            onChange={(e) => {
              const file = e.target.files?.[0];
              e.target.value = '';
              if (file) setDialog({ kind: 'import', file });
            }}
          />
        </div>
        {error && <p role="alert">{error}</p>}
        {loading && items.length === 0 && <p className="muted">Cargando…</p>}
        {!loading && !error && items.length === 0 && (
          <p className="muted">
            La biblioteca no tiene configuraciones. Guarda la de un paquete con «Guardar como configuración…» (vista Configuración) o importa un .zip.
          </p>
        )}
        <ul aria-label="Configuraciones">
          {items.map((item) => (
            <ConfigRow key={item.name} item={item} active={item.name === name} onSelect={() => onSelect(item.name)} />
          ))}
        </ul>
      </aside>
      <section className="lib-detail" aria-label="Configuración elegida">
        {selected ? (
          <>
            <div className="lib-detail__head">
              <h3>{selected.name}</h3>
              <div className="lib-detail__actions">
                <Button size="sm" onClick={() => exportItem('keep')}>
                  Exportar .zip
                </Button>
                <Button size="sm" onClick={() => exportItem('strip')} title="Cada clave se cambia por una variable de entorno y se lista cuál">
                  Exportar sin claves…
                </Button>
                <Button size="sm" onClick={() => guarded({ kind: 'rename' })}>
                  Renombrar…
                </Button>
                <Button size="sm" variant="danger" onClick={() => guarded({ kind: 'delete' })}>
                  Borrar…
                </Button>
              </div>
            </div>
            {selected.problems && selected.problems.length > 0 && <p role="alert">{selected.problems.join('; ')}</p>}
            <LibraryConfigEditor key={selected.name} name={selected.name} ConfigPanel={ConfigPanel} onSaved={() => void reload()} />
          </>
        ) : name && !loading ? (
          <p role="alert">No existe la configuración «{name}» en la biblioteca.</p>
        ) : (
          <p className="muted lib-detail__empty">Elige una configuración de la lista para editarla.</p>
        )}
      </section>
      {dialog?.kind === 'rename' && selected && (
        <NameDialog
          title="Renombrar configuración"
          label="Nombre de la configuración"
          initial={selected.name}
          validate={(n) => validateName(n, names.filter((other) => other !== selected.name), 'una configuración llamada')}
          confirmLabel="Renombrar"
          onClose={close}
          onConfirm={rename}
        />
      )}
      {dialog?.kind === 'delete' && selected && (
        <ConfirmDialog title="Borrar configuración" confirmLabel="Borrar" danger onClose={close} onConfirm={remove}>
          <p>¿Borrar «{selected.name}» de la biblioteca? No afecta a ningún paquete (lo aplicado antes ya es del paquete) y no se puede deshacer.</p>
        </ConfirmDialog>
      )}
      {dialog?.kind === 'variables' && (
        <VariablesDialog names={dialog.names} onClose={close}>
          <p>La configuración se exportó sin claves. Quien la use tiene que definir estas variables de entorno:</p>
        </VariablesDialog>
      )}
      {dialog?.kind === 'import' && (
        <NameDialog
          title="Importar configuración"
          label="Nombre de la configuración"
          initial={importNameFor(dialog.file.name)}
          validate={(n) => validateName(n, names, 'una configuración llamada')}
          confirmLabel="Importar"
          hint="Nombre con el que se guardará en la biblioteca. Las claves cifradas con otra contraseña habrá que reintroducirlas."
          onClose={close}
          onConfirm={(importName) => importZip(dialog.file, importName)}
        />
      )}
    </div>
  );
}

function ConfigRow({ item, active, onSelect }: { item: LibraryItemDto; active: boolean; onSelect: () => void }) {
  return (
    <li>
      <button type="button" className="lib-item" aria-pressed={active} onClick={onSelect}>
        <span className="lib-item__name">{item.name}</span>
        {item.hasSecrets && (
          <span className="pk-badge" title="Guarda claves de API (cifradas)">
            Claves
          </span>
        )}
        {item.description && <span className="lib-item__desc">{item.description}</span>}
        <span className="lib-item__date">{formatUpdatedAt(item.updatedAt)}</span>
      </button>
    </li>
  );
}
