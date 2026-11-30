import type {
  ErcVisualDocument,
  ErkVisualDocument,
  StudioFilePayload,
  StudioProjectPayload,
} from './types';

async function request<T>(url: string, init?: RequestInit): Promise<T> {
  const res = await fetch(url, {
    headers: { 'Content-Type': 'application/json' },
    ...init,
  });
  const data = await res.json();
  if (!res.ok) {
    throw new Error(data?.error || `HTTP ${res.status}`);
  }
  return data as T;
}

export const studioApi = {
  getProject: () => request<StudioProjectPayload>('/api/project'),

  openFile: (path: string, activeBlockId?: string | null) => {
    const q = new URLSearchParams({ path });
    if (activeBlockId) q.set('activeBlockId', activeBlockId);
    return request<StudioFilePayload>(`/api/file?${q}`);
  },

  parseErk: (path: string, source: string, activeBlockId?: string | null) =>
    request<StudioFilePayload>('/api/erk/parse', {
      method: 'POST',
      body: JSON.stringify({ path, source, activeBlockId }),
    }),

  serializeErk: (path: string, doc: ErkVisualDocument, activeBlockId?: string | null) =>
    request<StudioFilePayload>('/api/erk/serialize', {
      method: 'POST',
      body: JSON.stringify({ path, doc, activeBlockId }),
    }),

  parseErc: (path: string, source: string) =>
    request<StudioFilePayload>('/api/erc/parse', {
      method: 'POST',
      body: JSON.stringify({ path, source }),
    }),

  serializeErc: (path: string, doc: ErcVisualDocument) =>
    request<StudioFilePayload>('/api/erc/serialize', {
      method: 'POST',
      body: JSON.stringify({ path, doc }),
    }),

  saveFile: (path: string, source: string, activeBlockId?: string | null) =>
    request<StudioFilePayload>('/api/file/save', {
      method: 'POST',
      body: JSON.stringify({ path, source, activeBlockId }),
    }),

  createFile: (path: string, kind: 'Config' | 'Kojo') =>
    request<StudioFilePayload>('/api/file/create', {
      method: 'POST',
      body: JSON.stringify({ path, kind }),
    }),
};
