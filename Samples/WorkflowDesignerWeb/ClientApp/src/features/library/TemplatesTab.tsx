// Pestaña «Plantillas» de la biblioteca (RF-20, RF-24): lista con descripción, parámetros y requisitos; detalle con vista previa en
// lienzo de solo lectura; insertar en el paquete abierto, editar metadatos y parámetros, renombrar, borrar, importar y exportar.
// Todo es por copia: nada de esto toca un paquete (los steps ya insertados son del paquete).
import { useEffect, useRef, useState } from 'react';
import { MAX_PACKAGE_BYTES } from '../../api/client';
import type { LibraryItemDto, TemplateDetailDto } from '../../api/types';
import { validateName } from '../../domain';
import { downloadBlob } from '../../shared/download';
import { formatUpdatedAt } from '../../shared/format';
import { Button, ConfirmDialog, NameDialog, useToast } from '../../shared/ui';
import { errorMessage, importNameFor, useApi, useLibraryTemplates, usePackages, useTemplateUi } from '../../state';
import { EditTemplateDialog } from './EditTemplateDialog';
import { TemplateDetail, type TemplatePreviewComponent } from './TemplateDetail';

type Dialog = { kind: 'rename' } | { kind: 'delete' } | { kind: 'edit' } | { kind: 'import'; file: File };

export interface TemplatesTabProps {
  /** Plantilla elegida en la URL (null = ninguna). */
  name: string | null;
  onSelect: (name: string | null, options?: { force?: boolean }) => void;
  /** Vista previa en lienzo de solo lectura (la pasa la app). */
  Preview: TemplatePreviewComponent;
}

export function TemplatesTab({ name, onSelect, Preview }: TemplatesTabProps) {
  const api = useApi();
  const { show } = useToast();
  const { current } = usePackages();
  const { requestInsert, notifyTemplatesChanged, templatesRevision } = useTemplateUi();
  const { items, loading, error, reload } = useLibraryTemplates();
  const [dialog, setDialog] = useState<Dialog | null>(null);
  const [detail, setDetail] = useState<TemplateDetailDto | null>(null);
  const [detailError, setDetailError] = useState<string | null>(null);
  const picker = useRef<HTMLInputElement>(null);
  const selected = items.find((i) => i.name === name) ?? null;
  const names = items.map((i) => i.name);
  const fail = (e: unknown) => show(errorMessage(e), 'error');
  const close = () => setDialog(null);

  useEffect(() => {
    setDetail(null);
    setDetailError(null);
    if (!selected) return undefined;
    let alive = true;
    api.getTemplate(selected.name).then(
      (d) => alive && setDetail(d),
      (e: unknown) => alive && setDetailError(errorMessage(e)),
    );
    return () => {
      alive = false;
    };
  }, [api, selected?.name, selected?.sha256, templatesRevision]);

  const changed = async (next: string | null) => {
    notifyTemplatesChanged();
    await reload();
    onSelect(next, { force: true });
  };

  const exportItem = () =>
    selected &&
    api.exportLibraryItem('templates', selected.name).then(({ blob, fileName }) => {
      if (!downloadBlob(fileName, blob)) show('No se pudo descargar.', 'error');
    }, fail);

  const rename = (newName: string) => {
    if (!selected) return;
    close();
    api.renameLibraryItem('templates', selected.name, newName).then(async () => {
      await changed(newName);
      show(`Renombrada a «${newName}». Los paquetes no cambian.`, 'success');
    }, fail);
  };

  const remove = () => {
    if (!selected) return;
    close();
    const old = selected.name;
    api.deleteLibraryItem('templates', old).then(async () => {
      await changed(null);
      show(`«${old}» borrada de la biblioteca. Los paquetes no cambian.`, 'success');
    }, fail);
  };

  const importZip = (file: File, importName: string) => {
    close();
    if (file.size > MAX_PACKAGE_BYTES) return show('El zip supera el límite de 20 MiB.', 'error');
    api.importLibraryItem('templates', file, importName).then(async () => {
      notifyTemplatesChanged();
      await reload();
      onSelect(importName);
      show(`«${importName}» importada.`, 'success');
    }, fail);
  };

  return (
    <div className="lib-split">
      <aside className="lib-list" aria-label="Plantillas de la biblioteca">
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
            aria-label="Elegir una plantilla .zip"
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
          <p className="muted">La biblioteca no tiene plantillas. Guarda una desde el lienzo (Mayús+clic para varios steps, «Guardar como plantilla…») o importa un .zip.</p>
        )}
        <ul aria-label="Plantillas">
          {items.map((item) => (
            <TemplateRow key={item.name} item={item} active={item.name === name} onSelect={() => onSelect(item.name)} />
          ))}
        </ul>
      </aside>
      <section className="lib-detail" aria-label="Plantilla elegida">
        {selected ? (
          <>
            <div className="lib-detail__head">
              <h3>{selected.name}</h3>
              <div className="lib-detail__actions">
                <Button
                  size="sm"
                  variant="primary"
                  disabled={!current || current.readOnly}
                  title={current ? 'Abre el formulario de parámetros y copia los steps al paquete abierto' : 'Abre un paquete para insertarla'}
                  onClick={() => requestInsert(selected.name)}
                >
                  Insertar en el paquete abierto…
                </Button>
                <Button size="sm" onClick={() => setDialog({ kind: 'edit' })} disabled={!detail}>
                  Editar…
                </Button>
                <Button size="sm" onClick={() => void exportItem()}>
                  Exportar .zip
                </Button>
                <Button size="sm" onClick={() => setDialog({ kind: 'rename' })}>
                  Renombrar…
                </Button>
                <Button size="sm" variant="danger" onClick={() => setDialog({ kind: 'delete' })}>
                  Borrar…
                </Button>
              </div>
            </div>
            {selected.problems && selected.problems.length > 0 && <p role="alert">{selected.problems.join('; ')}</p>}
            {detailError && <p role="alert">{detailError}</p>}
            {!detail && !detailError && <p className="muted lib-detail__empty">Cargando…</p>}
            {detail && <TemplateDetail detail={detail} Preview={Preview} />}
          </>
        ) : name && !loading ? (
          <p role="alert">No existe la plantilla «{name}» en la biblioteca.</p>
        ) : (
          <p className="muted lib-detail__empty">Elige una plantilla de la lista para ver sus parámetros y su vista previa.</p>
        )}
      </section>
      {dialog?.kind === 'edit' && selected && detail && (
        <EditTemplateDialog
          name={selected.name}
          detail={detail}
          onClose={close}
          onSaved={() => {
            close();
            notifyTemplatesChanged();
            void reload();
            show(`«${selected.name}» guardada. Los steps ya insertados no cambian.`, 'success');
          }}
        />
      )}
      {dialog?.kind === 'rename' && selected && (
        <NameDialog
          title="Renombrar plantilla"
          label="Nombre de la plantilla"
          initial={selected.name}
          validate={(n) => validateName(n, names.filter((other) => other !== selected.name), 'una plantilla llamada')}
          confirmLabel="Renombrar"
          onClose={close}
          onConfirm={rename}
        />
      )}
      {dialog?.kind === 'delete' && selected && (
        <ConfirmDialog title="Borrar plantilla" confirmLabel="Borrar" danger onClose={close} onConfirm={remove}>
          <p>¿Borrar «{selected.name}» de la biblioteca? No afecta a ningún paquete (lo insertado antes ya es del paquete) y no se puede deshacer.</p>
        </ConfirmDialog>
      )}
      {dialog?.kind === 'import' && (
        <NameDialog
          title="Importar plantilla"
          label="Nombre de la plantilla"
          initial={importNameFor(dialog.file.name)}
          validate={(n) => validateName(n, names, 'una plantilla llamada')}
          confirmLabel="Importar"
          hint="Nombre con el que se guardará en la biblioteca."
          onClose={close}
          onConfirm={(importName) => importZip(dialog.file, importName)}
        />
      )}
    </div>
  );
}

function TemplateRow({ item, active, onSelect }: { item: LibraryItemDto; active: boolean; onSelect: () => void }) {
  const parameters = item.parameters ?? [];
  return (
    <li>
      <button type="button" className="lib-item" aria-pressed={active} onClick={onSelect}>
        <span className="lib-item__name">{item.name}</span>
        {item.description && <span className="lib-item__desc">{item.description}</span>}
        <span className="lib-item__desc">
          {item.steps ?? '?'} steps · {parameters.length === 0 ? 'sin parámetros' : `parámetros: ${parameters.join(', ')}`}
        </span>
        {item.requires && (item.requires.profiles.length > 0 || item.requires.tools.length > 0) && (
          <span className="lib-item__desc">
            Requiere: {[...item.requires.profiles.map((r) => `perfil ${r}`), ...item.requires.tools.map((t) => `tool ${t}`)].join(', ')}
          </span>
        )}
        <span className="lib-item__date">{formatUpdatedAt(item.updatedAt)}</span>
      </button>
    </li>
  );
}
