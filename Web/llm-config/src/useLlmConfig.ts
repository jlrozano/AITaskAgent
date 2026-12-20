// Estado del editor: carga (info, tipos de servicio, entorno), borrador con detección de cambios, validación local y guardado.
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { errorText, LlmConfigError, type LlmConfigClient, type SaveResult } from "./client.ts";
import { fmt, type Labels } from "./labels.ts";
import { normalizeApiKeys } from "./model/apiKey.ts";
import { fingerprint, fromWire, toWire } from "./model/environmentMapping.ts";
import { hasErrors, validateEnvironment, type EnvIssue } from "./model/environmentValidation.ts";
import type { EnvModel } from "./model/types.ts";
import { PROTOCOL, protocolCompatibility, type LlmConfigInfo, type ServiceType, type ValidationResult } from "./protocol.ts";

export type SaveStatus = "saved" | "dirty" | "saving" | "error";

export interface UseLlmConfigOptions {
  labels: Labels;
  onSaved?: (result: SaveResult) => void;
}

export interface UseLlmConfig {
  status: "loading" | "ready" | "error";
  loadError: string | null;
  info: LlmConfigInfo | null;
  serviceTypes: ServiceType[];
  draft: EnvModel | null;
  update: (change: (model: EnvModel) => EnvModel) => void;
  issues: EnvIssue[];
  dirty: boolean;
  saveStatus: SaveStatus;
  saveError: string | null;
  /** El servidor rechazó el guardado porque la configuración cambió desde que se cargó (409). */
  conflict: boolean;
  /** Avisos que devolvió el último guardado. */
  warnings: string[];
  /** Resultado de la última validación pedida al servidor. */
  serverValidation: ValidationResult | null;
  validating: boolean;
  templateNames: string[];
  refreshTemplates: () => void;
  save: () => Promise<boolean>;
  discard: () => void;
  validate: () => Promise<void>;
  reload: () => Promise<void>;
}

export function useLlmConfig(client: LlmConfigClient, { labels, onSaved }: UseLlmConfigOptions): UseLlmConfig {
  const [status, setStatus] = useState<UseLlmConfig["status"]>("loading");
  const [loadError, setLoadError] = useState<string | null>(null);
  const [info, setInfo] = useState<LlmConfigInfo | null>(null);
  const [serviceTypes, setServiceTypes] = useState<ServiceType[]>([]);
  const [draft, setDraft] = useState<EnvModel | null>(null);
  const [base, setBase] = useState("");
  const [saving, setSaving] = useState(false);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [conflict, setConflict] = useState(false);
  const [warnings, setWarnings] = useState<string[]>([]);
  const [serverValidation, setServerValidation] = useState<ValidationResult | null>(null);
  const [validating, setValidating] = useState(false);
  const [templateNames, setTemplateNames] = useState<string[]>([]);
  const etag = useRef<string | undefined>(undefined);
  const original = useRef<EnvModel | null>(null);

  const refreshTemplates = useCallback(() => {
    const templates = client.templates;
    if (!templates) return;
    templates
      .list()
      .then((list) => setTemplateNames(list.map((t) => t.name)))
      .catch(() => setTemplateNames([]));
  }, [client]);

  const reload = useCallback(async () => {
    setStatus("loading");
    setLoadError(null);
    try {
      const [i, types, env] = await Promise.all([client.getInfo(), client.getServiceTypes(), client.getEnvironment()]);
      // Un servidor de un protocolo anterior (/1 guarda `Roles`) no entiende lo que este editor escribe: no se carga, para no corromperlo.
      const compatibility = protocolCompatibility(i.protocol);
      if (compatibility === "older") throw new Error(fmt(labels.protocolTooOld, i.protocol, PROTOCOL));
      const notes = compatibility === "same" ? [] : [fmt(labels.protocolMismatch, String(i.protocol ?? ""), PROTOCOL)];
      const model = fromWire(env.environment);
      etag.current = env.etag;
      original.current = model;
      setInfo(i);
      setServiceTypes(types);
      setDraft(model);
      setBase(fingerprint(model));
      setSaveError(null);
      setConflict(false);
      setWarnings(env.etag ? notes : [...notes, labels.noEtag]);
      setServerValidation(null);
      setStatus("ready");
      if (i.features.templates) refreshTemplates();
    } catch (e) {
      setLoadError(errorText(e));
      setStatus("error");
    }
  }, [client, refreshTemplates, labels.noEtag, labels.protocolTooOld, labels.protocolMismatch]);

  useEffect(() => {
    void reload();
  }, [reload]);

  const update = useCallback((change: (model: EnvModel) => EnvModel) => {
    setSaveError(null);
    setDraft((current) => (current ? change(current) : current));
  }, []);

  const issues = useMemo(() => (draft ? validateEnvironment(normalizeApiKeys(draft), { serviceTypes, labels }) : []), [draft, serviceTypes, labels]);
  const dirty = draft !== null && fingerprint(draft) !== base;

  const save = useCallback(async (): Promise<boolean> => {
    if (!draft) return false;
    if (hasErrors(issues)) {
      const first = issues.find((i) => i.severity === "error")?.message ?? "";
      setSaveError(fmt(labels.fixBeforeSave, first));
      return false;
    }
    setSaving(true);
    setSaveError(null);
    setConflict(false);
    try {
      const result = await client.saveEnvironment(toWire(normalizeApiKeys(draft)), etag.current);
      // El servidor devuelve la configuración guardada con los secretos enmascarados: ese es el nuevo punto de partida.
      const saved = fromWire(result.environment);
      // Sin ETag en la respuesta no se pide otro por GET: podría ser de otra versión (alguien guardó entre medias) y taparía un conflicto.
      etag.current = result.etag;
      original.current = saved;
      setDraft(saved);
      setBase(fingerprint(saved));
      setWarnings(result.etag ? result.warnings : [...result.warnings, labels.noEtag]);
      setServerValidation(null);
      onSaved?.(result);
      return true;
    } catch (e) {
      if (e instanceof LlmConfigError && e.status === 409) {
        setConflict(true);
        setSaveError(labels.conflict);
      } else setSaveError([errorText(e), ...(e instanceof LlmConfigError ? e.errors : [])].join("\n"));
      return false;
    } finally {
      setSaving(false);
    }
  }, [client, draft, issues, labels, onSaved]);

  const discard = useCallback(() => {
    const model = original.current;
    if (!model) return;
    // Se parte de una copia del último estado guardado (con uids nuevos, para que los formularios se reinicien).
    const copy = fromWire(toWire(model));
    setDraft(copy);
    setBase(fingerprint(copy));
    setSaveError(null);
    setConflict(false);
  }, []);

  const validate = useCallback(async () => {
    if (!draft) return;
    setValidating(true);
    try {
      setServerValidation(await client.validate(toWire(normalizeApiKeys(draft))));
    } catch (e) {
      setServerValidation({ errors: [errorText(e), ...(e instanceof LlmConfigError ? e.errors : [])], warnings: [] });
    } finally {
      setValidating(false);
    }
  }, [client, draft]);

  const saveStatus: SaveStatus = saving ? "saving" : saveError ? "error" : dirty ? "dirty" : "saved";
  return { status, loadError, info, serviceTypes, draft, update, issues, dirty, saveStatus, saveError, conflict, warnings, serverValidation, validating, templateNames, refreshTemplates, save, discard, validate, reload };
}
