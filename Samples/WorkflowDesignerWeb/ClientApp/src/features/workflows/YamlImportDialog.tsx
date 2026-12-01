// Diálogo «Importar YAML»: pegar o subir un .yaml; confirma antes de sustituir el documento en edición.
import { CodeEditor } from '../../shared/code';
import { Button, Dialog, Field } from '../../shared/ui';
import { useYamlImport } from './useYamlImport';
import { describeError } from './workflowNames';

export function YamlImportDialog({ open, onClose }: { open: boolean; onClose: () => void }) {
  const imp = useYamlImport(onClose);
  const confirming = imp.pending !== null;

  return (
    <Dialog
      open={open}
      onClose={onClose}
      title="Importar YAML"
      footer={
        confirming ? (
          <>
            <Button onClick={imp.cancelReplace}>Volver</Button>
            <Button variant="danger" onClick={imp.confirmReplace}>
              Reemplazar documento
            </Button>
          </>
        ) : (
          <>
            <Button onClick={onClose}>Cancelar</Button>
            <Button variant="primary" onClick={() => void imp.parse()} busy={imp.busy} disabled={imp.text.trim() === ''}>
              Importar
            </Button>
          </>
        )
      }
    >
      {confirming ? (
        <p role="alert">El documento actual se sustituirá por el importado y quedará «sin guardar». Podrás deshacerlo solo recargando el workflow desde el disco. ¿Continuar?</p>
      ) : (
        <div className="wf-import">
          <Field label="YAML del workflow">
            {(control) => (
              <CodeEditor {...control} className="wf-import__text" language="yaml" rows={12} value={imp.text} onChange={imp.setText} />
            )}
          </Field>
          <label className="wf-import__file">
            O sube un fichero:{' '}
            <input
              type="file"
              accept=".yaml,.yml,text/yaml"
              onChange={(e) => {
                const file = e.target.files?.[0];
                if (file) void imp.readFile(file);
              }}
            />
          </label>
          {imp.errors.length > 0 && (
            <ul role="alert" aria-label="Errores de importación" className="wf-import__errors">
              {imp.errors.map((error, i) => (
                <li key={i}>{describeError(error)}</li>
              ))}
            </ul>
          )}
        </div>
      )}
    </Dialog>
  );
}
