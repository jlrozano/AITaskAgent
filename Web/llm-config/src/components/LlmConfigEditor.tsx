import { useMemo, useState } from "react";
import type { LlmConfigClient, SaveResult } from "../client.ts";
import { LlmConfigProvider, ProviderListingsProvider } from "../context.tsx";
import { defaultLabels, fmt, type Labels } from "../labels.ts";
import { useLlmConfig } from "../useLlmConfig.ts";
import { ProvidersEditor } from "./ProvidersEditor.tsx";
import { RolesEditor } from "./RolesEditor.tsx";
import { SaveBar } from "./SaveBar.tsx";
import { TemplatesEditor } from "./TemplatesEditor.tsx";
import { Button, cx, Tabs, tabPanelProps } from "./ui.tsx";

export type SectionId = "providers" | "roles" | "templates";

export interface LlmConfigEditorProps {
  client: LlmConfigClient;
  /** Textos de la interfaz (español por defecto); basta pasar los que se quieran cambiar. */
  labels?: Partial<Labels>;
  /** Secciones a mostrar y su orden (por defecto todas; `templates` solo si el servidor las ofrece). */
  sections?: readonly SectionId[];
  /** Se llama tras cada guardado correcto. */
  onSaved?: (result: SaveResult) => void;
  className?: string;
}

const ID_PREFIX = "alc";

/** Editor completo de la configuración LLM: pestañas Proveedores, Roles y Plantillas, y barra de guardado. */
export function LlmConfigEditor({ client, labels: overrides, sections = ["providers", "roles", "templates"], onSaved, className }: LlmConfigEditorProps) {
  const labels = useMemo<Labels>(() => ({ ...defaultLabels, ...overrides }), [overrides]);
  const config = useLlmConfig(client, { labels, onSaved });
  const [tab, setTab] = useState<SectionId>(sections[0] ?? "providers");

  const available = sections.filter((s) => s !== "templates" || (config.info?.features.templates === true && client.templates !== undefined));
  const tabs = available.map((id) => ({ id, label: id === "providers" ? labels.tabProviders : id === "roles" ? labels.tabRoles : labels.tabTemplates }));
  const active = available.includes(tab) ? tab : (available[0] ?? "providers");

  if (config.status === "loading") return <p className={cx("alc-root", "alc-muted", className)}>{labels.loading}</p>;
  if (config.status === "error" || !config.draft) {
    return (
      <div className={cx("alc-root", className)}>
        <p className="alc-error" role="alert">
          {fmt("{0} {1}", labels.loadError, config.loadError ?? "")}
        </p>
        <Button onClick={() => void config.reload()}>{labels.retry}</Button>
      </div>
    );
  }
  const tabProps = { model: config.draft, update: config.update, issues: config.issues };
  return (
    <LlmConfigProvider labels={labels} client={client} serviceTypes={config.serviceTypes} templateNames={config.templateNames} refreshTemplates={config.refreshTemplates}>
      <ProviderListingsProvider client={client} update={config.update}>
        <div className={cx("alc-root", "alc-editor", className)}>
          <SaveBar
            status={config.saveStatus}
            error={config.saveError}
            conflict={config.conflict}
            warnings={config.warnings}
            serverValidation={config.serverValidation}
            validating={config.validating}
            onSave={() => void config.save()}
            onDiscard={config.discard}
            onValidate={() => void config.validate()}
            onReload={() => void config.reload()}
          />
          {tabs.length > 1 && <Tabs tabs={tabs} value={active} onChange={setTab} label={labels.sectionsAria} idPrefix={ID_PREFIX} />}
          <div className="alc-body" {...tabPanelProps(ID_PREFIX, active)}>
            {active === "providers" && <ProvidersEditor {...tabProps} />}
            {active === "roles" && <RolesEditor {...tabProps} />}
            {active === "templates" && client.templates && <TemplatesEditor client={client.templates} onChanged={config.refreshTemplates} />}
          </div>
        </div>
      </ProviderListingsProvider>
    </LlmConfigProvider>
  );
}
