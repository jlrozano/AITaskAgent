import assert from "node:assert/strict";
import test from "node:test";
import {
  agentChanges, applyItem, descriptionProblem, disableChoice, disableValue, emptySkillFile, MAX_DESCRIPTION, nameProblem, patchItem,
  nobodyCanUse, replaceItem, skillDraftProblems, skillFileChanged, skillFileNobodyCanUse, skillPayload, toggleName,
} from "../src/invocation.ts";

const a = { name: "a", on: true };
const b = { name: "b", on: false };

test("applyItem replaces by name keeping the order, and appends an unknown one", () => {
  assert.deepEqual(applyItem([a, b], { name: "a", on: false }), [{ name: "a", on: false }, b]);
  assert.deepEqual(applyItem([a], b), [a, b]);
});

test("patchItem merges into one item only and does not mutate", () => {
  const list = [a, b];
  assert.deepEqual(patchItem(list, "b", { on: true }), [a, { name: "b", on: true }]);
  assert.equal(list[1]!.on, false);
});

test("descriptionProblem: empty, whitespace, too long and valid", () => {
  assert.equal(descriptionProblem(""), "empty");
  assert.equal(descriptionProblem("   "), "empty");
  assert.equal(descriptionProblem("x".repeat(MAX_DESCRIPTION)), null);
  assert.equal(descriptionProblem("x".repeat(MAX_DESCRIPTION + 1)), "tooLong");
  assert.equal(descriptionProblem(" ok "), null);
});


test("replaceItem removes, renames and restores keeping the list sorted by name", () => {
  const list = [{ name: "a" }, { name: "m" }, { name: "z" }];
  assert.deepEqual(replaceItem(list, "m", null), [{ name: "a" }, { name: "z" }]);
  assert.deepEqual(replaceItem(list, "m", { name: "b" }), [{ name: "a" }, { name: "b" }, { name: "z" }]);
  assert.deepEqual(replaceItem(list, "q", { name: "q" }).map((x) => x.name), ["a", "m", "q", "z"]);
  // A replacement that already had a row (a skill restored to its built-in self) keeps one row only.
  assert.deepEqual(replaceItem(list, "z", { name: "m" }).map((x) => x.name), ["a", "m"]);
});

test("nameProblem follows the rule of skill and agent names", () => {
  assert.equal(nameProblem(""), "empty");
  for (const ok of ["relato", "a1", "relato-corto", "x".repeat(64)]) assert.equal(nameProblem(ok), null, ok);
  for (const bad of ["Relato", "-a", "a-", "a--b", "a b", "../x", "a/b", "x".repeat(65), "ñ"]) assert.equal(nameProblem(bad), "invalid", bad);
});

test("skillDraftProblems: a blank skill has every problem, a filled one none", () => {
  assert.deepEqual(skillDraftProblems(emptySkillFile()), ["name.empty", "description.empty", "body.empty"]);
  assert.deepEqual(skillDraftProblems({ ...emptySkillFile(), name: "Bad", description: "d", body: "b" }), ["name.invalid"]);
  assert.deepEqual(skillDraftProblems({ ...emptySkillFile(), name: " ok ", description: "d", body: "b" }), []);
});

test("skillFileChanged ignores blank-vs-null hints, surrounding blanks and line ends", () => {
  const a = { name: "s", description: "d", argumentHint: null, userInvocable: true, disableModelInvocation: true, body: "x\ny" };
  assert.equal(skillFileChanged(a, { ...a, argumentHint: "  ", description: " d ", body: "x\r\ny\n" }), false);
  assert.equal(skillFileChanged(a, { ...a, disableModelInvocation: null }), true);
  assert.equal(skillFileChanged(a, { ...a, userInvocable: false }), true);
  assert.equal(skillFileChanged(a, { ...a, body: "x" }), true);
});

test("skillPayload trims the text fields and sends a blank hint as null", () => {
  const p = skillPayload({ name: " s ", description: " d ", argumentHint: "  ", userInvocable: false, disableModelInvocation: null, body: "  keep  " });
  assert.deepEqual(p, { name: "s", description: "d", argumentHint: null, userInvocable: false, disableModelInvocation: null, body: "  keep  " });
});

test("disable-model-invocation round-trips through the select", () => {
  for (const v of [true, false, null]) assert.equal(disableValue(disableChoice(v)), v);
  assert.equal(disableChoice(null), "explicit");
});

test("toggleName adds at the end once and removes", () => {
  assert.deepEqual(toggleName(["a"], "b", true), ["a", "b"]);
  assert.deepEqual(toggleName(["a", "b"], "a", true), ["b", "a"]);
  assert.deepEqual(toggleName(["a", "b"], "a", false), ["b"]);
});

test("agentChanges sends only what changed, and tools and skills only for a full edit", () => {
  const before = { description: "d", profile: null, systemPrompt: "p\n", tools: ["a", "b"], skills: [] };
  const same = { description: " d ", profile: "", systemPrompt: "p", tools: ["b", "a"], skills: [] };
  assert.deepEqual(agentChanges(before, same, { profileEditable: true, fullEdit: true }), {});
  assert.deepEqual(agentChanges(before, { ...same, systemPrompt: "q", tools: ["a"] }, { profileEditable: true, fullEdit: true }), { systemPrompt: "q", tools: ["a"] });
  assert.deepEqual(agentChanges(before, { ...same, tools: ["a"], skills: ["s"] }, { profileEditable: true, fullEdit: false }), {});
  // A shipped agent may go back to the flow's profile (""); a library agent always names one.
  const pinned = { ...before, profile: "rb" };
  assert.deepEqual(agentChanges(pinned, { ...same, profile: "" }, { profileEditable: true, fullEdit: false }), { profile: "" });
  assert.deepEqual(agentChanges(pinned, { ...same, profile: "" }, { profileEditable: true, fullEdit: true }), {});
  assert.deepEqual(agentChanges(before, { ...same, profile: "rb" }, { profileEditable: false, fullEdit: false }), {});
});

test("nobodyCanUse only when the user and the model are both kept out; internal use (menu off, model on) is fine", () => {
  assert.equal(nobodyCanUse({ userInvocable: false, modelInvocable: false }), true);
  assert.equal(nobodyCanUse({ userInvocable: false, modelInvocable: true }), false);
  assert.equal(nobodyCanUse({ userInvocable: true, modelInvocable: false }), false);
  assert.equal(skillFileNobodyCanUse({ userInvocable: false, disableModelInvocation: true }), true);
  assert.equal(skillFileNobodyCanUse({ userInvocable: false, disableModelInvocation: null }), false);
  assert.equal(skillFileNobodyCanUse({ userInvocable: true, disableModelInvocation: true }), false);
});
