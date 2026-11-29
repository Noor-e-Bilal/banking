import { signPayload } from './deviceKeyManager';

export type StepUpChallenge = {
  challengeId: string;
  nonce: string;
  canonicalPayload: string;
  expiresAt: string;
};

export type StepUpHandler = (challenge: StepUpChallenge) => Promise<{ nonce: string; signatureBase64: string }>;

type RequestOptions = {
  method?: string;
  headers?: Record<string, string>;
  body?: unknown;
  idempotent?: boolean;
  stepUp?: StepUpHandler;
  retry?: boolean;
};

let accessToken: string | null = null;
let refreshToken: string | null = null;
let deviceId: string | null = null;
let refreshInFlight: Promise<string | null> | null = null;

export const bankingClient = {
  configure(opts: { accessToken?: string; refreshToken?: string; deviceId?: string }) {
    if (opts.accessToken !== undefined) accessToken = opts.accessToken;
    if (opts.refreshToken !== undefined) refreshToken = opts.refreshToken;
    if (opts.deviceId !== undefined) deviceId = opts.deviceId;
  },

  async request<T>(baseUrl: string, path: string, opts: RequestOptions = {}): Promise<T> {
    const headers: Record<string, string> = {
      'Content-Type': 'application/json',
      ...(opts.headers ?? {}),
    };
    if (accessToken) headers.Authorization = `Bearer ${accessToken}`;
    if (opts.idempotent) headers['Idempotency-Key'] = crypto.randomUUID();

    const res = await fetch(`${baseUrl}${path}`, {
      method: opts.method ?? 'GET',
      headers,
      body: opts.body ? JSON.stringify(opts.body) : undefined,
    });

    if (res.status === 401 && !opts.retry) {
      const refreshed = await singleFlightRefresh(baseUrl);
      if (refreshed) {
        return this.request<T>(baseUrl, path, { ...opts, retry: true });
      }
    }

    if (res.status === 403) {
      const err = await res.json().catch(() => ({}));
      if (err?.errorCode === 'STEP_UP_REQUIRED' && opts.stepUp) {
        const signed = await opts.stepUp({
          challengeId: err.challengeId,
          nonce: err.nonce,
          canonicalPayload: err.canonicalPayload,
          expiresAt: err.expiresAt,
        });
        return this.request<T>(baseUrl, path, {
          ...opts,
          retry: true,
          headers: {
            ...(opts.headers ?? {}),
            'X-Step-Up-Nonce': signed.nonce,
            'X-Step-Up-Signature': signed.signatureBase64,
          },
        });
      }
      throw err;
    }

    if (!res.ok) {
      throw await res.json().catch(() => ({ errorCode: 'HTTP_ERROR', status: res.status }));
    }

    return res.json() as Promise<T>;
  },
};

async function singleFlightRefresh(baseUrl: string): Promise<string | null> {
  if (!refreshToken || !deviceId) return null;
  if (!refreshInFlight) {
    refreshInFlight = (async () => {
      const res = await fetch(`${baseUrl}/api/v1/auth/refresh`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ refreshToken, deviceId }),
      });
      if (!res.ok) return null;
      const data = await res.json();
      accessToken = data.accessToken ?? data.AccessToken ?? null;
      refreshToken = data.refreshToken ?? data.RefreshToken ?? refreshToken;
      return accessToken;
    })().finally(() => {
      refreshInFlight = null;
    });
  }
  return refreshInFlight;
}

export async function signStepUp(privateKey: CryptoKey, challenge: StepUpChallenge) {
  const signatureBase64 = await signPayload(privateKey, challenge.canonicalPayload);
  return { nonce: challenge.nonce, signatureBase64 };
}
