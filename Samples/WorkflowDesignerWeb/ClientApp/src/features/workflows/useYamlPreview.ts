// YAML en vivo del documento: se pide a la API con debounce (el documento cambia en cada arrastre de propiedad).
import { useEffect, useState } from 'react';
import { errorMessage, useApi, useWorkflow } from '../../state';

export const YAML_DEBOUNCE_MS = 300;

export function useYamlPreview(debounceMs = YAML_DEBOUNCE_MS) {
  const api = useApi();
  const { document } = useWorkflow();
  const [yaml, setYaml] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);

  useEffect(() => {
    let alive = true;
    setLoading(true);
    const timer = setTimeout(() => {
      api.toYaml(document).then(
        (r) => {
          if (!alive) return;
          setYaml(r.yaml);
          setError(null);
          setLoading(false);
        },
        (e: unknown) => {
          if (!alive) return;
          setError(errorMessage(e));
          setLoading(false);
        },
      );
    }, debounceMs);
    return () => {
      alive = false;
      clearTimeout(timer);
    };
  }, [api, document, debounceMs]);

  return { yaml, error, loading, document };
}
