export type OutputMode = "SpeakerOnly" | "CaptionOnly" | "Both";
export type EngineId = "fake" | "cohere" | "soniox";
export type CaptionState = "Partial" | "Final" | "Interrupted";
export type TranslationState =
  | "NotProvided"
  | "Pending"
  | "Partial"
  | "Final"
  | "Interrupted";
export type EngineStatus =
  | "Stopped"
  | "Connecting"
  | "Running"
  | "Reconnecting"
  | "Faulted";

export interface GlossaryEntry {
  wrong: string;
  correct: string;
}

export interface SettingsDto {
  captureDeviceId: string | null;
  renderDeviceId: string | null;
  outputMode: OutputMode;
  engineId: EngineId;
  captionFontSize: number;
  captionBarHeight: number;
  captionBarFontSize: number;
  alwaysOnTopBar: boolean;
  sourceLanguageHint: string;
  targetLanguage: string;
  sonioxModel: string;
  minutesFolderPath: string | null;
  autoRecord: boolean;
  remoteServerUrl: string;
  glossaryEntries: GlossaryEntry[];
  glossaryHints: string[];
}

export interface SettingsPatchDto {
  captureDeviceId?: string | null;
  renderDeviceId?: string | null;
  outputMode?: OutputMode;
  engineId?: EngineId;
  captionFontSize?: number;
  captionBarHeight?: number;
  captionBarFontSize?: number;
  alwaysOnTopBar?: boolean;
  sourceLanguageHint?: string;
  targetLanguage?: string;
  sonioxModel?: string;
  minutesFolderPath?: string | null;
  autoRecord?: boolean;
  remoteServerUrl?: string;
  glossaryEntries?: GlossaryEntry[];
  glossaryHints?: string[];
}

export interface EngineOptionDto {
  id: EngineId;
  displayName: string;
}

export interface AudioDeviceDto {
  id: string;
  name: string;
  isDefault: boolean;
}

export interface AudioDevicesDto {
  capture: AudioDeviceDto[];
  render: AudioDeviceDto[];
}

export interface SecretStatusDto {
  hasSonioxKey: boolean;
  hasRemoteToken: boolean;
}

export interface CablePromptDto {
  kind: "none" | "offer_switch" | "offer_install";
  cableName: string | null;
}

export interface CaptionRowDto {
  sentenceId: string;
  sourceText: string;
  sourceState: CaptionState;
  targetText: string | null;
  translationState: TranslationState;
  sourceLanguage: string | null;
  engineName: string | null;
  timestamp: string;
}

export interface BootstrapDto {
  settings: SettingsDto;
  engines: EngineOptionDto[];
  devices: AudioDevicesDto;
  secrets: SecretStatusDto;
  resolvedMinutesDir: string;
  cablePrompt: CablePromptDto;
  initialNotices: string[];
  rows: CaptionRowDto[];
  isRunning: boolean;
  isViewingLoadedMinutes: boolean;
  transmitStatusText: string;
}

export interface ActionResultDto {
  ok: boolean;
  notice: string | null;
  settings?: SettingsDto;
  resolvedMinutesDir?: string;
}

export interface TelemetryDto {
  running: boolean;
  mode: OutputMode;
  captureActive: boolean;
  playbackActive: boolean;
  engineActive: boolean;
  inputPeak: number;
  captureName: string | null;
  renderName: string | null;
  engineId: string | null;
  engineName: string | null;
  engineStatus: EngineStatus;
  sentBytes: number;
  droppedChunks: number;
  playbackOverflows: number;
  queueLength: number;
  queueCapacity: number;
  lastFinalLatencyMs: number | null;
  transmitStatusText: string;
  recording: boolean;
  recordingElapsedSec: number;
}

export interface CaptionUpsertEventDto {
  revision: number;
  rows: CaptionRowDto[];
}

export interface CaptionResetEventDto {
  revision: number;
  rows: CaptionRowDto[];
  isViewingLoadedMinutes: boolean;
}

export interface ManualSaveCheckDto {
  hasContent: boolean;
  selectedPath: string | null;
  primaryPath: string | null;
  secondaryPath: string | null;
  existingPaths: string[];
  notice: string | null;
}

export interface SessionNoticeEventDto {
  message: string;
}

export interface SettingsUpdatedEventDto {
  settings: SettingsDto;
  resolvedMinutesDir: string;
  transmitStatusText: string;
}

export interface CaptionBarModeEventDto {
  active: boolean;
}

export type SecretKeyType = "soniox" | "cohere";

export interface LanguageOption {
  code: string;
  name: string;
}

export const SOURCE_LANGUAGE_OPTIONS: readonly LanguageOption[] = [
  { code: "", name: "자동 감지" },
  { code: "en", name: "영어 (en)" },
  { code: "ja", name: "일본어 (ja)" },
  { code: "zh", name: "중국어 (zh)" },
  { code: "ko", name: "한국어 (ko)" },
  { code: "de", name: "독일어 (de)" },
  { code: "fr", name: "프랑스어 (fr)" },
  { code: "es", name: "스페인어 (es)" },
];

export const TARGET_LANGUAGE_OPTIONS: readonly LanguageOption[] =
  SOURCE_LANGUAGE_OPTIONS.filter((opt) => opt.code !== "");

export const CAPTION_FONT_MIN = 12;
export const CAPTION_FONT_MAX = 40;
export const CAPTION_FONT_STEP = 2;

export const CAPTION_BAR_HEIGHT_MIN = 84;
export const CAPTION_BAR_HEIGHT_MAX = 420;
export const CAPTION_BAR_HEIGHT_STEP = 16;

export const CAPTION_BAR_FONT_MIN = 12;
export const CAPTION_BAR_FONT_MAX = 40;
export const CAPTION_BAR_FONT_STEP = 2;

export const MAX_GLOSSARY_ITEMS = 200;
export const MAX_GLOSSARY_TEXT_LEN = 120;

export function clampRange(value: number, min: number, max: number): number {
  if (!Number.isFinite(value)) return min;
  return Math.max(min, Math.min(max, Math.round(value)));
}

export function clampCaptionFontSize(value: number): number {
  return clampRange(value, CAPTION_FONT_MIN, CAPTION_FONT_MAX);
}

export function clampCaptionBarHeight(value: number): number {
  return clampRange(value, CAPTION_BAR_HEIGHT_MIN, CAPTION_BAR_HEIGHT_MAX);
}

export function clampCaptionBarFontSize(value: number): number {
  return clampRange(value, CAPTION_BAR_FONT_MIN, CAPTION_BAR_FONT_MAX);
}

export const DEFAULT_SETTINGS: SettingsDto = {
  captureDeviceId: null,
  renderDeviceId: null,
  outputMode: "CaptionOnly",
  engineId: "fake",
  captionFontSize: 18,
  captionBarHeight: 132,
  captionBarFontSize: 18,
  alwaysOnTopBar: true,
  sourceLanguageHint: "",
  targetLanguage: "ko",
  sonioxModel: "stt-rt-v6",
  minutesFolderPath: null,
  autoRecord: true,
  remoteServerUrl: "ws://100.92.119.24:8790/ws/transcribe",
  glossaryEntries: [],
  glossaryHints: [],
};
