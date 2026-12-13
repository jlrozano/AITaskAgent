// Deriva entre los tipos de protocol.ts y el esquema: cada tabla `Record<keyof X, true>` la exige completa el compilador
// (`npm run typecheck`), y aquí se compara con las `properties` del esquema. Un campo en un lado y no en el otro falla.
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it } from "vitest";
import type {
  AnswerRequest, CancelRequest, DoneEvent, ErrorEvent, MessageRequest, NoticeEvent, ProposalEvent, QuestionEvent, StepCompletedEvent,
  StepInputEvent, StepStartedEvent, TextDeltaEvent, ThinkingDeltaEvent, ToolCompletedEvent, ToolStartedEvent, TurnStartEvent, UsageEvent,
} from "../src/protocol.ts";

const schema = JSON.parse(readFileSync(resolve(import.meta.dirname, "../schema/chat-protocol.schema.json"), "utf8")) as { $defs: Record<string, { properties?: Record<string, unknown> }> };

type Keys<T> = Record<keyof T, true>;
const env = { type: true, turnId: true, seq: true } as const;

const tables: Record<string, Record<string, true>> = {
  TurnStart: { ...env, sessionId: true, task: true, provider: true, model: true, baseVersion: true, autoApprove: true, approvalMode: true, learningEnabled: true, modelRef: true, attachments: true } satisfies Keys<TurnStartEvent>,
  TextDelta: { ...env, text: true } satisfies Keys<TextDeltaEvent>,
  ThinkingDelta: { ...env, text: true } satisfies Keys<ThinkingDeltaEvent>,
  ToolStarted: { ...env, callId: true, name: true, label: true, where: true, input: true, stepId: true, display: true } satisfies Keys<ToolStartedEvent>,
  ToolCompleted: { ...env, callId: true, name: true, ok: true, summary: true, elapsedMs: true, errorCode: true, sampleRowsSent: true, output: true, outputTruncated: true, stepId: true, display: true } satisfies Keys<ToolCompletedEvent>,
  StepStarted: { ...env, stepId: true, name: true, label: true, kind: true, attempt: true, detail: true, display: true } satisfies Keys<StepStartedEvent>,
  StepInput: { ...env, stepId: true, input: true, inputTruncated: true } satisfies Keys<StepInputEvent>,
  StepCompleted: { ...env, stepId: true, ok: true, elapsedMs: true, errorCode: true, summary: true, model: true, inputTokens: true, outputTokens: true, costUsd: true, display: true } satisfies Keys<StepCompletedEvent>,
  Usage: { ...env, provider: true, model: true, inputTokens: true, cachedInputTokens: true, outputTokens: true, reasoningTokens: true, turn: true, estimatedCost: true, currency: true } satisfies Keys<UsageEvent>,
  Notice: { ...env, code: true, message: true } satisfies Keys<NoticeEvent>,
  Question: { ...env, callId: true, question: true, kind: true, options: true, stage: true, header: true, multiSelect: true, questions: true, final: true, partial: true, submitLabel: true } satisfies Keys<QuestionEvent>,
  Proposal: { ...env, proposalId: true, baseVersion: true, revision: true, summary: true, operations: true, changes: true, document: true, validation: true } satisfies Keys<ProposalEvent>,
  Error: { ...env, code: true, message: true, retryable: true } satisfies Keys<ErrorEvent>,
  Done: { ...env, reason: true, usage: true, steps: true, toolCalls: true, elapsedMs: true } satisfies Keys<DoneEvent>,
  MessageRequest: { type: true, text: true, sessionId: true, task: true, document: true, context: true, options: true } satisfies Keys<MessageRequest>,
  AnswerRequest: { type: true, callId: true, sessionId: true, approved: true, answers: true, items: true, text: true, comment: true, document: true, context: true, options: true } satisfies Keys<AnswerRequest>,
  CancelRequest: { type: true, sessionId: true, turnId: true } satisfies Keys<CancelRequest>,
};

describe("protocol.ts y el esquema no derivan", () => {
  for (const [def, keys] of Object.entries(tables)) {
    it(`$defs/${def}: mismos campos en el tipo y en el esquema`, () => {
      const props = schema.$defs[def]?.properties;
      expect(props, `falta $defs/${def}`).toBeDefined();
      expect(Object.keys(props!).sort()).toEqual(Object.keys(keys).sort());
    });
  }
});
