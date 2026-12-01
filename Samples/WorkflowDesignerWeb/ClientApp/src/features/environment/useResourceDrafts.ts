// Borradores de recursos del workspace con nombre y texto (schemas y prompts): altas, bajas y ediciones quedan en
// memoria hasta que `save()` las envía. Una sola implementación para las dos pestañas.
import { useCallback, useMemo, useRef, useState } from 'react';
import { errorMessage } from '../../state';

export interface ResourceDraft {
  text: string;
  /** Texto del servidor; `null` = recurso nuevo aún sin guardar. */
  original: string | null;
  loadError?: string;
}

export interface ResourceOps {
  /** Nombres que existen en el servidor. */
  names: string[];
  load: (name: string) => Promise<string>;
  save: (name: string, text: string) => Promise<void>;
  remove: (name: string) => Promise<void>;
  /** Mensaje de error de un texto, o null si es válido. Los textos con error impiden guardar. */
  validate?: (text: string) => string | null;
  initialText: string;
}

export interface ResourceDrafts {
  /** Servidor + nuevos − borrados, ordenados. */
  names: string[];
  draftOf: (name: string) => ResourceDraft | undefined;
  open: (name: string) => void;
  setText: (name: string, text: string) => void;
  create: (name: string) => void;
  remove: (name: string) => void;
  /** El nombre ya está ocupado (también por un borrado pendiente). */
  isTaken: (name: string) => boolean;
  dirty: boolean;
  /** Errores de validación por nombre (solo de los borradores con cambios). */
  errors: Record<string, string>;
  save: () => Promise<string[]>;
  discard: () => void;
}

const isChanged = (d: ResourceDraft) => d.original === null || d.text !== d.original;

export function useResourceDrafts(ops: ResourceOps): ResourceDrafts {
  const [drafts, setDrafts] = useState<Record<string, ResourceDraft>>({});
  const [deleted, setDeleted] = useState<string[]>([]);
  const latest = useRef(ops);
  latest.current = ops;
  const draftsRef = useRef(drafts);
  draftsRef.current = drafts;
  const inFlight = useRef(new Set<string>());

  const open = useCallback((name: string) => {
    const { names, load } = latest.current;
    if (!names.includes(name) || inFlight.current.has(name)) return;
    inFlight.current.add(name);
    load(name)
      .then((text) => setDrafts((c) => (c[name] ? c : { ...c, [name]: { text, original: text } })))
      .catch((e: unknown) => setDrafts((c) => (c[name] ? c : { ...c, [name]: { text: '', original: '', loadError: errorMessage(e) } })))
      .finally(() => inFlight.current.delete(name));
  }, []);

  const setText = useCallback((name: string, text: string) => {
    setDrafts((c) => (c[name] ? { ...c, [name]: { ...c[name], text } } : c));
  }, []);

  const create = useCallback((name: string) => {
    setDrafts((c) => ({ ...c, [name]: { text: latest.current.initialText, original: null } }));
  }, []);

  const remove = useCallback((name: string) => {
    const isNew = draftsRef.current[name]?.original === null;
    setDrafts((c) => Object.fromEntries(Object.entries(c).filter(([n]) => n !== name)));
    if (!isNew && latest.current.names.includes(name)) setDeleted((d) => (d.includes(name) ? d : [...d, name]));
  }, []);

  const names = useMemo(() => {
    const all = new Set([...ops.names, ...Object.keys(drafts).filter((n) => drafts[n]?.original === null)]);
    return [...all].filter((n) => !deleted.includes(n)).sort((a, b) => a.localeCompare(b));
  }, [ops.names, drafts, deleted]);

  const errors = useMemo(() => {
    const found: Record<string, string> = {};
    for (const [name, d] of Object.entries(drafts)) {
      const message = isChanged(d) ? ops.validate?.(d.text) ?? null : null;
      if (message) found[name] = message;
    }
    return found;
  }, [drafts, ops]);

  const dirty = deleted.length > 0 || Object.values(drafts).some(isChanged);

  const save = useCallback(async (): Promise<string[]> => {
    const failures: string[] = [];
    for (const name of deleted) {
      try {
        await latest.current.remove(name);
        setDeleted((d) => d.filter((n) => n !== name));
      } catch (e) {
        failures.push(`${name}: ${errorMessage(e)}`);
      }
    }
    for (const [name, d] of Object.entries(drafts)) {
      if (!isChanged(d)) continue;
      try {
        await latest.current.save(name, d.text);
        setDrafts((c) => (c[name] ? { ...c, [name]: { ...c[name], original: d.text } } : c));
      } catch (e) {
        failures.push(`${name}: ${errorMessage(e)}`);
      }
    }
    return failures;
  }, [drafts, deleted]);

  const discard = useCallback(() => {
    setDrafts({});
    setDeleted([]);
  }, []);

  const isTaken = useCallback((name: string) => names.includes(name) || deleted.includes(name), [names, deleted]);

  return { names, draftOf: (name) => drafts[name], open, setText, create, remove, isTaken, dirty, errors, save, discard };
}
