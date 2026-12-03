/// <reference types="vite/client" />

interface ImportMetaEnv {
  /** Optional absolute base URL of the catalogue API. Empty means "same origin, under /api". */
  readonly VITE_API_BASE_URL?: string;
}

interface ImportMeta {
  readonly env: ImportMetaEnv;
}
