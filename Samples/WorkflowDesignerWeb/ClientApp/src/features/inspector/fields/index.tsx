import type { ComponentType } from 'react';
import type { FieldKind } from '../schemaToFields';
import { BooleanField } from './BooleanField';
import { CodeField } from './CodeField';
import { EnumField } from './EnumField';
import { IntListField } from './IntListField';
import { JsonField } from './JsonField';
import { NumberField } from './NumberField';
import { PromptField } from './PromptField';
import { ProfileField } from './ProfileField';
import { ScriptNamesField } from './ScriptNamesField';
import { StringField } from './StringField';
import { StringListField } from './StringListField';
import { StringMapField } from './StringMapField';
import { ToolsField } from './ToolsField';
import type { FieldInputProps } from './types';

export type { FieldContext, FieldInputProps } from './types';
export { BooleanField, CodeField, EnumField, IntListField, JsonField, NumberField, PromptField, ProfileField, ScriptNamesField, StringField, StringListField, StringMapField, ToolsField };

const MultilineField = (props: FieldInputProps) => <StringField {...props} multiline />;

/** Componente de campo por tipo de campo. */
export const FIELD_COMPONENTS: Record<FieldKind, ComponentType<FieldInputProps>> = {
  string: StringField,
  text: MultilineField,
  code: CodeField,
  prompt: PromptField,
  profile: ProfileField,
  number: NumberField,
  boolean: BooleanField,
  enum: EnumField,
  stringList: StringListField,
  intList: IntListField,
  stringMap: StringMapField,
  tools: ToolsField,
  scriptNames: ScriptNamesField,
  json: JsonField,
};
