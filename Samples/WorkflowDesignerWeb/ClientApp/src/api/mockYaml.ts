// Emisor de YAML aproximado para la API simulada (el bueno es el del backend). Escribe un YAML v2 válido:
// claves estructurales primero, propiedades después y contenedores al final; los objetos van en estilo flujo (JSON).
import type { ContainerValue, JsonValue, StepNodeDto, WorkflowDocumentDto } from './types';

function scalar(value: JsonValue): string {
  if (value === null) return '~';
  if (typeof value === 'string') return /^[A-Za-z_][\w .{}-]*$/.test(value) && !/^(true|false|null|yes|no|~)$/i.test(value) && !value.includes(': ')
    ? value
    : JSON.stringify(value);
  return JSON.stringify(value);
}

function emitValue(key: string, value: JsonValue, indent: string): string[] {
  if (typeof value === 'string' && value.includes('\n')) {
    return [`${indent}${key}: |`, ...value.split('\n').map((line) => `${indent}  ${line}`)];
  }
  return [`${indent}${key}: ${scalar(value)}`];
}

function emitSteps(steps: StepNodeDto[], indent: string): string[] {
  return steps.flatMap((step) => emitStep(step, indent));
}

function emitContainer(name: string, value: ContainerValue, indent: string): string[] {
  if (Array.isArray(value)) return [`${indent}${name}:`, ...emitSteps(value, `${indent}  `)];
  return [
    `${indent}${name}:`,
    ...Object.entries(value).flatMap(([key, steps]) => [`${indent}  ${scalar(key)}:`, ...emitSteps(steps, `${indent}    `)]),
  ];
}

function emitStep(step: StepNodeDto, indent: string): string[] {
  const inner = `${indent}  `;
  const lines = [`${indent}- id: ${scalar(step.id)}`];
  if (step.type !== undefined) lines.push(`${inner}type: ${scalar(step.type)}`);
  if (step.dependsOn?.length) lines.push(`${inner}dependsOn: [${step.dependsOn.map(scalar).join(', ')}]`);
  if (step.inputSchema) lines.push(`${inner}inputSchema: ${scalar(step.inputSchema)}`);
  if (step.outputSchema) lines.push(`${inner}outputSchema: ${scalar(step.outputSchema)}`);
  if (step.hooks && Object.keys(step.hooks).length > 0) {
    lines.push(`${inner}hooks:`, ...Object.entries(step.hooks).map(([slot, name]) => `${inner}  ${scalar(slot)}: ${scalar(name)}`));
  }
  if (step.validators?.length) lines.push(`${inner}validators: [${step.validators.map(scalar).join(', ')}]`);
  if (step.resultValidators?.length) lines.push(`${inner}resultValidators: [${step.resultValidators.map(scalar).join(', ')}]`);
  for (const [key, value] of Object.entries(step.properties)) lines.push(...emitValue(key, value, inner));
  for (const [name, value] of Object.entries(step.containers ?? {})) lines.push(...emitContainer(name, value, inner));
  return lines;
}

export function emitYaml(document: WorkflowDocumentDto): string {
  return [`name: ${scalar(document.name)}`, 'steps:', ...emitSteps(document.steps, '  '), ''].join('\n');
}
