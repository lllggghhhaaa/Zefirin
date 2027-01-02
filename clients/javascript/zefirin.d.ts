export interface FileInfo {
  path: string;
  contentType: string;
  length: number;
  storedLength: number;
  sha256: string;
  modified: string;
  publicUrl?: string | null;
  /** In cold storage: reading it takes longer the first time. */
  cold?: boolean;
  /** Of what was uploaded, if something else is stored: private data was removed, or a smaller video took its place. */
  sentSha256?: string | null;
}

export interface VideoVersion {
  /** Until it is Ready, its address gives the original. Original: for good, as it would not be smaller. */
  state: 'None' | 'Waiting' | 'Ready' | 'Original';
  length?: number | null;
  url?: string | null;
}

export interface VideoInfo {
  path: string;
  seconds: number;
  /** As it is shown; 0 without a picture. */
  width: number;
  height: number;
  frameRate: number;
  videoCodec?: string | null;
  audioCodec?: string | null;
  hdr: boolean;
  views: number;
  /** By name, such as "720p". */
  versions: Record<string, VideoVersion>;
}

export interface VideoQueue {
  /** False if the server has no FFmpeg. */
  available: boolean;
  waiting: number;
  /** progress is from 0 to 1, and null while it waits. */
  next: { path: string; version: string; added: string; progress?: number | null }[];
  /** These three since the server's start. */
  replaced: number;
  replacedBytes: number;
  storedBytes: number;
  processorPercent: number;
  problem?: string | null;
}

export interface WriteOptions {
  contentType?: string;
  /** Fails with status 412 if there is a file already. */
  ifNew?: boolean;
  /** Fails with status 412 unless the current file has this content. */
  ifSha256?: string;
}

export interface BatchOperation {
  action: 'Info' | 'Put' | 'Delete' | 'Copy' | 'Move';
  path: string;
  /** Copy and Move: the new path. */
  to?: string;
  /** Put: the content in Base64. */
  data?: string;
  contentType?: string;
  ifNew?: boolean;
  ifSha256?: string;
  /** Put without data: uses a file of the project that has this content. Status 404 if there is none. */
  sha256?: string;
}

export interface FolderResult {
  files: number;
  bytes: number;
  /** How many stay as they were. */
  failed: number;
  /** Why; at most 100 of them. */
  problems: { path: string; status: number; error: string; message: string }[];
}

export interface BatchResult {
  status: number;
  file?: FileInfo | null;
  error?: string | null;
  message?: string | null;
}

export interface SignRequest {
  method?: 'GET' | 'PUT';
  path: string;
  /** Seconds. */
  expiresIn: number;
  isPrefix?: boolean;
  maxLength?: number;
  contentType?: string;
  version?: number;
  /** PUT only: the upload fails with status 412 if there is a file already. */
  ifNew?: boolean;
}

/** The most useful of what the server sends. */
export interface ProjectInfo {
  id: string;
  slug: string;
  name: string;
  created: string;
  files: number;
  /** Of these files, before compression. */
  bytes: number;
  /** What they take on the drives, after compression. */
  storedBytes: number;
  /** Parts of unfinished uploads. */
  uploadBytes: number;
  limits: NonNullable<ProjectConfig['limits']>;
  publicPaths: string[];
  presets: Record<string, ImagePreset>;
}

export interface UsageInfo {
  /** Its first day, in UTC. */
  month: string;
  requests: number;
  bytesReceived: number;
  bytesSent: number;
}

export interface UsageDay {
  /** In UTC, such as "2026-01-31". */
  day: string;
  requests: number;
  bytesReceived: number;
  bytesSent: number;
  /** At the end of the day; null if not known. */
  files?: number | null;
  bytes?: number | null;
}

export interface ImagePreset {
  width?: number;
  height?: number;
  fit?: 'Inside' | 'Cover';
  position?: string;
  quality?: number;
  formats?: ('Jxl' | 'Avif' | 'WebP')[];
  animated?: boolean;
  early?: boolean;
  prefix?: string;
}

/** All settings of a project but those with secrets. */
export interface ProjectConfig {
  name?: string;
  publicPaths?: string[];
  versions?: { keepDays: number; maxVersions?: number };
  /** Only the server's admin key can change them. */
  limits?: { maxBytes?: number; maxFiles?: number; requestsPerMinute?: number; maxMonthlyBytes?: number };
  rules?: { prefix: string; maxFileBytes?: number; contentTypes?: string[]; writeOnce?: boolean; metadata?: 'RemovePrivate' | 'RemoveAll' | 'Keep' }[];
  presets?: Record<string, ImagePreset>;
  origin?: { connection: string; prefix?: string; from?: string };
  cold?: { connection: string; afterDays?: number; prefix?: string; to?: string; minBytes?: number };
  backups?: Record<string, { connection: string; interval: 'Hourly' | 'Daily' | 'Weekly'; from?: string; to?: string; hour?: number; day?: string }>;
  /** PNGs are stored as JPEG XL without loss, which changes their hash, length and type. */
  storePngAsJxl?: boolean;
  videos?: {
    enabled?: boolean; replace?: boolean; replaceHdr?: boolean; early?: string[]; av1Views?: number; sizes?: number[]; hlsSizes?: number[]; maxHeight?: number; h264Quality?: number; av1Quality?: number;
    minSaving?: number; opusKilobits?: number; aacKilobits?: number; rules?: { prefix: string; enabled?: boolean; replace?: boolean; replaceHdr?: boolean; early?: string[]; av1Views?: number }[];
  };
}

export class ZefirinError extends Error {
  readonly status: number;
  /** Such as "not_found"; undefined if the answer didn't come from Zefirin. */
  readonly code?: string;
}

export class ZefirinProject {
  constructor(options: { url: string; project: string; key: string; retryDelay?: number });
  /** From 1 MB on, it asks first whether the project has the content already, and then sends only the hash. */
  put(path: string, content: string | ArrayBuffer | Uint8Array, options?: WriteOptions): Promise<FileInfo>;
  /** Stores a file without sending it, if the project has its content already. Null if it must be uploaded. */
  putKnown(path: string, sha256: string, options?: WriteOptions): Promise<FileInfo | null>;
  /** In parts over several connections. With sha256, nothing is sent if the project has this content. */
  putLarge(path: string, blob: Blob, options?: WriteOptions & { sha256?: string;  connections?: number; onProgress?: (sent: number, total: number) => void }): Promise<FileInfo>;
  get(path: string, options?: { from?: number; to?: number; preset?: string; version?: string }): Promise<Response | null>;
  /** The project's videos must be processed. */
  videos(path: string): Promise<VideoInfo>;
  /** What is made now, and what waits. */
  videos(): Promise<VideoQueue>;
  info(path: string): Promise<FileInfo | null>;
  /** False if there was no such file. */
  delete(path: string, options?: { ifSha256?: string }): Promise<boolean>;
  copy(path: string, to: string, options?: { ifNew?: boolean }): Promise<FileInfo>;
  move(path: string, to: string, options?: { ifNew?: boolean }): Promise<FileInfo>;
  /** Folders end in "/"; "" as the target is the top of the project. dryRun only counts the files. */
  deleteFolder(path: string, options?: { dryRun?: boolean }): Promise<FolderResult>;
  /** With ifNew, files that are there already stay, and count as failed. */
  copyFolder(path: string, to: string, options?: { ifNew?: boolean; dryRun?: boolean }): Promise<FolderResult>;
  moveFolder(path: string, to: string, options?: { ifNew?: boolean; dryRun?: boolean }): Promise<FolderResult>;
  list(prefix?: string): AsyncGenerator<FileInfo>;
  listPage(prefix?: string, options?: { cursor?: string; folders?: boolean }): Promise<{ files: FileInfo[]; folders: string[]; next?: string | null }>;
  /** Files with this text anywhere in their path. */
  search(text: string, prefix?: string): AsyncGenerator<FileInfo>;
  /** The project itself: its number of files, their size and its settings. Not for keys that are limited to a prefix. */
  project(): Promise<ProjectInfo>;
  /** This month. */
  usage(): Promise<UsageInfo>;
  /** The last days, up to 90, today last. */
  usageDays(days?: number): Promise<UsageDay[]>;
  /** Needs a key of scope Admin, as does setConfig. */
  config(): Promise<ProjectConfig>;
  /** Makes the settings exactly these: what is missing is turned off. dryRun only tells what would change. */
  setConfig(config: ProjectConfig, options?: { dryRun?: boolean }): Promise<{ changes: string[]; config: ProjectConfig }>;
  /** Up to 1,000. One that fails doesn't stop the others: look at each result's status. */
  batch(operations: BatchOperation[]): Promise<BatchResult[]>;
  /** For what the key itself may do. More than an hour needs a key of scope Admin. */
  sign(request: SignRequest): Promise<{ url: string; expires: string }>;
}

export function isWebhookValid(secret: string, signature: string | null | undefined, body: string | Uint8Array, options?: { maxAgeSeconds?: number }): Promise<boolean>;
