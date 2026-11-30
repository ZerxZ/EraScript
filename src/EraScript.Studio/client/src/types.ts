export interface VisualDiagnosticDto {
  code: string;
  severity: 'Error' | 'Warning' | 'Info' | string;
  message: string;
  line: number;
  column: number;
}

export interface StudioFileNode {
  path: string;
  name: string;
  fileKind: 'Config' | 'Kojo' | 'Script' | string;
  group: 'data' | 'kojo' | 'scripts' | string;
}

export interface StudioCharacterSummary {
  key: string;
  name: string;
  callName: string;
  bio: string;
  favor: number;
  talents: string[];
  filePath: string;
}

export interface StudioNamedEntry {
  key: string;
  name: string;
  desc: string;
  kind?: 'bool' | 'graded' | 'enum' | string | null;
  min?: number | null;
  max?: number | null;
  values?: string[] | null;
  labels?: Record<string, string> | null;
}

export interface StudioProjectMetadata {
  characters: StudioCharacterSummary[];
  talents: StudioNamedEntry[];
  locations: StudioNamedEntry[];
  items: StudioNamedEntry[];
  flags: StudioNamedEntry[];
  expressions: string[];
}

export interface StudioProjectPayload {
  rootPath: string;
  files: StudioFileNode[];
  metadata: StudioProjectMetadata;
}

export interface ErkVisualAttributeArg {
  name?: string | null;
  value: string;
}

export interface ErkVisualAttribute {
  name: string;
  arguments: ErkVisualAttributeArg[];
}

export interface ErkConditionBranch {
  id: string;
  condition?: string | null;
  line: number;
  blocks: ErkVisualBlock[];
}

export interface ErkChoiceItem {
  id: string;
  choiceId: string;
  label: string;
  when?: string | null;
  lock?: string | null;
  reason?: string | null;
  line: number;
  blocks: ErkVisualBlock[];
}

export type ErkBlockKind =
  | 'narration'
  | 'dialogue'
  | 'action'
  | 'action_block'
  | 'condition'
  | 'choice_group'
  | 'return'
  | 'comment';

export interface ErkVisualBlock {
  id: string;
  kind: ErkBlockKind;
  line: number;
  speaker?: string | null;
  expression?: string | null;
  text?: string | null;
  code?: string | null;
  branches?: ErkConditionBranch[] | null;
  choices?: ErkChoiceItem[] | null;
}

export interface ErkVisualSection {
  id: string;
  name: string;
  parameters: string[];
  attributes: ErkVisualAttribute[];
  blocks: ErkVisualBlock[];
  startLine: number;
}

export interface VisualFlowNode {
  id: string;
  blockId?: string | null;
  kind: string;
  title: string;
  subtitle: string;
  speaker?: string | null;
  expression?: string | null;
  line: number;
  column: number;
  row: number;
}

export interface VisualFlowEdge {
  from: string;
  to: string;
  label?: string | null;
  kind: string;
}

export interface VisualFlowGraph {
  nodes: VisualFlowNode[];
  edges: VisualFlowEdge[];
}

export interface ErkVisualDocument {
  filePath: string;
  boundCharacter?: string | null;
  headerComments: string[];
  imports: string[];
  sections: ErkVisualSection[];
  diagnostics: VisualDiagnosticDto[];
  flowGraph: VisualFlowGraph;
  paraTranzCount: number;
}

export interface StageCharacterState {
  key: string;
  displayName: string;
  expression: string;
  isSpeaking: boolean;
}

export interface StageChoicePreview {
  choiceId: string;
  label: string;
  whenExpr?: string | null;
  lockExpr?: string | null;
  reason?: string | null;
  firstBlockId?: string | null;
}

export interface ErkStageSnapshot {
  activeBlockId?: string | null;
  line: number;
  sectionName: string;
  background: string;
  transition?: string | null;
  bgm?: string | null;
  cameraZoom: number;
  charactersOnStage: StageCharacterState[];
  speakerKey?: string | null;
  speakerName?: string | null;
  expression?: string | null;
  text: string;
  isNarration: boolean;
  activeChoices: StageChoicePreview[];
  actionLog: string[];
}

export interface ErcFieldItem {
  key: string;
  valueType: 'string' | 'number' | 'bool' | 'string_array' | 'expr';
  stringValue?: string | null;
  numberValue?: number | null;
  boolValue?: boolean | null;
  arrayValues?: string[] | null;
  rawExpr?: string | null;
}

export interface ErcDataBlock {
  id: string;
  kind: string;
  key: string;
  line: number;
  fields: ErcFieldItem[];
}

export interface ErcConstantItem {
  name: string;
  valueExpr: string;
  line: number;
}

export interface ErcAssertItem {
  conditionExpr: string;
  message?: string | null;
  line: number;
}

export interface ErcVisualDocument {
  filePath: string;
  headerComments: string[];
  includes: string[];
  constants: ErcConstantItem[];
  asserts: ErcAssertItem[];
  defaults: ErcFieldItem[];
  blocks: ErcDataBlock[];
  diagnostics: VisualDiagnosticDto[];
}

export interface StudioFilePayload {
  path: string;
  fileKind: 'Config' | 'Kojo' | 'Script' | string;
  source: string;
  erkDoc?: ErkVisualDocument | null;
  ercDoc?: ErcVisualDocument | null;
  stageSnapshot?: ErkStageSnapshot | null;
  compiledLua: string;
  diagnostics: VisualDiagnosticDto[];
}
