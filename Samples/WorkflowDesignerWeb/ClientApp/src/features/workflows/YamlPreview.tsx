// Vista previa del YAML del documento en edición: solo lectura, copiar, descargar e importar.
import { useState } from 'react';
import { copyText } from '../../shared/clipboard';
import { downloadText } from '../../shared/download';
import { Button, useToast } from '../../shared/ui';
import { useYamlPreview } from './useYamlPreview';
import { YamlImportDialog } from './YamlImportDialog';
import { YamlView } from './YamlView';
import './workflows.css';

export function YamlPreview() {
  const { yaml, error, loading, document } = useYamlPreview();
  const { show } = useToast();
  const [importing, setImporting] = useState(false);
  const fileName = `${document.name || 'workflow'}.yaml`;

  return (
    <div className="wf-yamlpanel">
      <div className="wf-yamlpanel__bar">
        <Button size="sm" onClick={async () => show((await copyText(yaml)) ? 'YAML copiado.' : 'No se pudo copiar.')} disabled={yaml === ''}>
          Copiar
        </Button>
        <Button size="sm" onClick={() => !downloadText(fileName, yaml) && show('No se pudo descargar.', 'error')} disabled={yaml === ''}>
          Descargar .yaml
        </Button>
        <Button size="sm" onClick={() => setImporting(true)}>
          Importar YAML…
        </Button>
        {loading && <span className="muted">Actualizando…</span>}
      </div>
      {error && <p role="alert" className="wf-yamlpanel__error">{error}</p>}
      <YamlView yaml={yaml} />
      <YamlImportDialog open={importing} onClose={() => setImporting(false)} />
    </div>
  );
}
