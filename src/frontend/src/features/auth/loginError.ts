import type { TFunction } from 'i18next';
import { isAxiosError } from 'axios';

import type { ProblemDetails } from '@/api/client';
import { problemMessage, problemOf } from '@/lib/problems';

/**
 * The sentence for a failed call on a sign-in screen.
 *
 * `useApiError` is the app-wide funnel, but it raises an AntD `message` toast —
 * wrong here: the mockup puts the failure inside the card, where the eye already
 * is, and a sign-in error is about the form rather than about the app.
 */
export function loginErrorMessage(t: TFunction, e: unknown): string {
  // A refusal the server named (ADR-0037): our sentence, in the user's language.
  const problem = problemOf(e);
  if (problem) return problemMessage(t, problem);

  if (!isAxiosError(e)) return t('auth.login.genericError');

  const data = e.response?.data as ProblemDetails | undefined;
  const firstFieldError = Object.values(data?.errors ?? {})
    .flat()
    .find((m): m is string => typeof m === 'string' && m.length > 0);

  return firstFieldError ?? data?.detail ?? t('auth.login.genericError');
}
