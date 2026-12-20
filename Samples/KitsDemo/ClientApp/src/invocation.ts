// Pure side of the "Skills / Agents / Commands" sub-tabs of the Configuration tab: the shapes of /api/invocation, how a
// server item replaces the one in the list, and the client-side checks of a description, a skill name and a skill draft
// (no DOM: the node tests import it).

export type InvocationKind = "skills" | "agents" | "commands";

export interface SkillItem {
  name: string;
  description: string;
  usage: string | null;
  /** "builtin": shipped with the demo, read only. "user": App_Data/skills, editable. */
  origin: "builtin" | "user";
  /** A user skill that hides a shipped one of the same name; deleting it restores the shipped one. */
  customized: boolean;
  editable: boolean;
  userInvocable: boolean;
  modelInvocable: boolean;
  defaults: { userInvocable: boolean; modelInvocable: boolean };
  overridden: boolean;
}
export interface AgentItem {
  name: string;
  description: string;
  origin: "system" | "catalog" | "library";
  /** The two agents of the system: the principal (the coordinator's own agent) and the agent creator. */
  role: "principal" | "creator" | null;
  profile: string | null;
  model: string | null;
  userInvocable: boolean;
  modelInvocable: boolean;
  /** null for library and system agents: nothing to restore. */
  defaults: { userInvocable: boolean; modelInvocable: boolean } | null;
  overridden: boolean;
  /** Its instructions (description, system prompt, profile) come from App_Data/agent-overrides. */
  contentOverridden: boolean;
  /** Full edit (a library agent): description, profile, system prompt, tools, skills. */
  editable: boolean;
  flagsApplicable: boolean;
  profileEditable: boolean;
}
export interface CommandItem {
  name: string;
  description: string;
  usage: string | null;
  /** "deterministic": code of the coordinator, no model and no prompt. "agent": runs `agent`. "host": a command of the host. */
  runs: "deterministic" | "agent" | "host";
  agent: string | null;
  enabled: boolean;
  defaults: { enabled: boolean };
  overridden: boolean;
}
export interface InvocationList {
  skills: SkillItem[];
  agents: AgentItem[];
  commands: CommandItem[];
  profiles: string[];
  tools: string[];
}

/** The fields of a SKILL.md the editor shows (the others are kept by the server). */
export interface SkillFile {
  name: string;
  description: string;
  argumentHint: string | null;
  userInvocable: boolean;
  disableModelInvocation: boolean | null;
  body: string;
}
export interface SkillDetail extends SkillItem {
  file: SkillFile;
  resources: string[];
  warnings: string[];
  /** The shipped skill a customized one hides. */
  original: SkillFile | null;
}
export interface AgentDetail extends AgentItem {
  systemPrompt: string;
  tools: string[];
  skills: string[];
  mode: string;
  original: { description: string; systemPrompt: string; profile: string | null } | null;
  /** Texts the host or the coordinator put after the agent's own instructions. */
  addedPrompts: { name: string; text: string }[];
}
export interface PromptItem {
  name: string;
  /** "host": the demo's own texts; "demo": a coordinator template the demo replaces; "framework": the package's. */
  source: "host" | "demo" | "framework";
  overridden: boolean;
  text: string;
}
export interface PromptList {
  directory: string | null;
  problem: string | null;
  items: PromptItem[];
}

export const MAX_DESCRIPTION = 1000;
export const MAX_NAME = 64;

/** `list` with the item of the same name replaced by `item` (appended if it was not there); the order of the others is kept. */
export function applyItem<T extends { name: string }>(list: readonly T[], item: T): T[] {
  return list.some((x) => x.name === item.name) ? list.map((x) => (x.name === item.name ? item : x)) : [...list, item];
}

/** `list` with `patch` merged into the item called `name` (the optimistic update before the server answers). */
export function patchItem<T extends { name: string }>(list: readonly T[], name: string, patch: Partial<T>): T[] {
  return list.map((x) => (x.name === name ? { ...x, ...patch } : x));
}

/** `list` (sorted by name, as the server sends the skills) without the item called `name`, plus `replacement` when given (a renamed or restored skill). */
export function replaceItem<T extends { name: string }>(list: readonly T[], name: string, replacement: T | null): T[] {
  const rest = list.filter((x) => x.name !== name && (!replacement || x.name !== replacement.name));
  if (!replacement) return rest;
  return [...rest, replacement].sort((a, b) => (a.name < b.name ? -1 : a.name > b.name ? 1 : 0));
}

/** What is wrong with a description, if anything: the server also checks it, this only saves the round trip. */
export function descriptionProblem(text: string): "empty" | "tooLong" | null {
  const s = text.trim();
  if (s.length === 0) return "empty";
  return s.length > MAX_DESCRIPTION ? "tooLong" : null;
}

/** The rule of skill and agent names (SlashInput.IsValidName): lowercase letters, digits and single hyphens, not at the ends, at most 64. */
export function nameProblem(name: string): "empty" | "invalid" | null {
  if (name.length === 0) return "empty";
  return name.length <= MAX_NAME && /^[a-z0-9]+(-[a-z0-9]+)*$/.test(name) ? null : "invalid";
}

export type SkillDraftProblem = "name.empty" | "name.invalid" | "description.empty" | "body.empty";

/** The problems of a skill draft the client can see (the server's parser has the last word). */
export function skillDraftProblems(file: SkillFile): SkillDraftProblem[] {
  const problems: SkillDraftProblem[] = [];
  const name = nameProblem(file.name.trim());
  if (name) problems.push(`name.${name}`);
  if (file.description.trim().length === 0) problems.push("description.empty");
  if (file.body.trim().length === 0) problems.push("body.empty");
  return problems;
}

/** A blank skill: callable by the user, never loaded by a model on its own. */
export function emptySkillFile(): SkillFile {
  return { name: "", description: "", argumentHint: null, userInvocable: true, disableModelInvocation: false, body: "" };
}

/** Whether two drafts differ in anything the editor saves (blank and null argument hints are the same). */
export function skillFileChanged(a: SkillFile, b: SkillFile): boolean {
  return (
    a.name.trim() !== b.name.trim() ||
    a.description.trim() !== b.description.trim() ||
    (a.argumentHint ?? "").trim() !== (b.argumentHint ?? "").trim() ||
    a.userInvocable !== b.userInvocable ||
    a.disableModelInvocation !== b.disableModelInvocation ||
    a.body.replace(/\r\n/g, "\n").trim() !== b.body.replace(/\r\n/g, "\n").trim()
  );
}

/** The body of a POST or PUT of a skill: trimmed text, an empty argument hint as null. */
export function skillPayload(file: SkillFile): SkillFile {
  const hint = (file.argumentHint ?? "").trim();
  return {
    name: file.name.trim(),
    description: file.description.trim(),
    argumentHint: hint.length > 0 ? hint : null,
    userInvocable: file.userInvocable,
    disableModelInvocation: file.disableModelInvocation,
    body: file.body,
  };
}

/**
 * `disable-model-invocation` as the value of a select, and back. `null` is the first format's `invocation: explicit`
 * (not listed to the principal, still grantable to agents); a file without either field is `false`.
 */
export type DisableChoice = "explicit" | "true" | "false";
export const disableChoice = (v: boolean | null): DisableChoice => (v === null ? "explicit" : v ? "true" : "false");
export const disableValue = (c: DisableChoice): boolean | null => (c === "explicit" ? null : c === "true");

/** `names` with `name` added (at the end) or removed. */
export function toggleName(names: readonly string[], name: string, on: boolean): string[] {
  const without = names.filter((n) => n !== name);
  return on ? [...without, name] : without;
}

/** Same names in any order. */
export function sameNames(a: readonly string[], b: readonly string[]): boolean {
  return a.length === b.length && a.every((n) => b.includes(n));
}

/** What the PUT of an agent's edit carries: only the fields that changed (nothing: an empty object). */
export function agentChanges(
  before: { description: string; profile: string | null; systemPrompt: string; tools: string[]; skills: string[] },
  after: { description: string; profile: string; systemPrompt: string; tools: string[]; skills: string[] },
  opts: { profileEditable: boolean; fullEdit: boolean },
): { description?: string; profile?: string; systemPrompt?: string; tools?: string[]; skills?: string[] } {
  const body: { description?: string; profile?: string; systemPrompt?: string; tools?: string[]; skills?: string[] } = {};
  if (after.description.trim() !== before.description.trim()) body.description = after.description.trim();
  if (opts.profileEditable && after.profile !== (before.profile ?? "")) {
    // A library agent always names a profile; for a shipped agent "" means "the flow's profile".
    if (after.profile || !opts.fullEdit) body.profile = after.profile;
  }
  const norm = (s: string) => s.replace(/\r\n/g, "\n").replace(/^\n+|\n+$/g, "");
  if (norm(after.systemPrompt) !== norm(before.systemPrompt)) body.systemPrompt = after.systemPrompt;
  if (opts.fullEdit && !sameNames(after.tools, before.tools)) body.tools = after.tools;
  if (opts.fullEdit && !sameNames(after.skills, before.skills)) body.skills = after.skills;
  return body;
}

/**
 * Whether nobody may use an agent or a skill: hidden from the user (`user-invocable: false`) and kept from every model
 * (`disable-model-invocation: true`). «Internal use» is the user's switch off and the model's on.
 */
export function nobodyCanUse(flags: { userInvocable: boolean; modelInvocable: boolean }): boolean {
  return !flags.userInvocable && !flags.modelInvocable;
}

/** The same for a skill draft in the editor (an unset `disable-model-invocation` does not close the skill to models). */
export function skillFileNobodyCanUse(file: Pick<SkillFile, "userInvocable" | "disableModelInvocation">): boolean {
  return !file.userInvocable && file.disableModelInvocation === true;
}
