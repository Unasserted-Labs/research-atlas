export class ApiError extends Error {
  constructor(message: string, public status: number) { super(message); this.name = 'ApiError'; }
}
export async function request<T>(path: string, init: RequestInit = {}): Promise<T> {
  const response = await fetch('/api' + path, {...init, headers: {'Content-Type':'application/json', ...init.headers}});
  if (!response.ok) {
    const body = await response.json().catch(() => null) as { detail?: string; title?: string } | null;
    throw new ApiError(body?.detail || body?.title || `Request failed (${response.status})`, response.status);
  }
  if (response.status === 204) return undefined as T;
  return await response.json() as T;
}
export const post = <T>(path: string, body: unknown = {}) => request<T>(path, { method: 'POST', body: JSON.stringify(body) });
export const errorMessage = (error: unknown) => error instanceof Error ? error.message : 'Something went wrong. Please try again.';
