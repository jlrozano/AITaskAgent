// @jlrozano/aitaskagent-llm-config: editor reutilizable de la configuración LLM que consume llm-config-protocol/2.
export * from "./protocol.ts";
export { createHttpClient, LlmConfigError, type EnvironmentResult, type HttpClientOptions, type LlmConfigClient, type SaveResult, type TemplatesClient } from "./client.ts";
export { defaultLabels, fmt, labelsEs, type Labels } from "./labels.ts";
export { LlmConfigContext, LlmConfigProvider, ProviderListingsProvider, useLabels, useLlmConfigContext, useProviderListings, type LlmConfigContextValue, type LlmConfigProviderProps, type ProviderListingsValue } from "./context.tsx";
export { useLlmConfig, type SaveStatus, type UseLlmConfig, type UseLlmConfigOptions } from "./useLlmConfig.ts";
export { LlmConfigEditor, normalizeSections, type LlmConfigEditorProps, type SectionId, type SectionIdInput } from "./components/LlmConfigEditor.tsx";
export { ProvidersEditor, ProviderForm, type EnvTabProps, type ProviderFormProps } from "./components/ProvidersEditor.tsx";
export { ProfilesEditor, ProfileForm, ProfileDefaultsForm, type ProfileFormProps, type ProfileDefaultsFormProps } from "./components/ProfilesEditor.tsx";
export { TemplatesEditor, type TemplatesEditorProps } from "./components/TemplatesEditor.tsx";
export { SaveBar, type SaveBarProps } from "./components/SaveBar.tsx";
export { ModelPicker, type ModelPickerProps, type ProviderModelValue } from "./components/ModelPicker.tsx";
export { SchemaFields, SchemaInferenceFieldset, type SchemaFieldsProps, type SchemaInferenceFieldsetProps } from "./components/SchemaFields.tsx";
export { SecretField, type SecretFieldProps } from "./components/forms.tsx";
// Modelo y validación (puros, sin React): útiles para anfitriones que quieran su propia interfaz.
export { fromWire, toWire, fingerprint, isLegacyEnvironment, LEGACY_KEYS } from "./model/environmentMapping.ts";
export { validateEnvironment, hasErrors, issueFor, type EnvIssue, type IssueSeverity, type ValidationContext } from "./model/environmentValidation.ts";
export { schemaProps, unionProps, findServiceType, serviceTypeTitle, serviceTypeDescription, type SchemaProp, type SchemaScope } from "./model/providerSchema.ts";
export type { EnvModel, ProviderModel, ProfileModel, ProfileDefaultsModel, InferenceModel } from "./model/types.ts";
