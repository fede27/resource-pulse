import { useCallback, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';

import {
  loginAcceptInvitation,
  loginChangePassword,
  loginCompleteGoogle,
  loginLinkGoogle,
  loginLogin,
  loginStartGoogle,
} from '@/api/generated/login/login';
import { LoginStep, ProblemCode } from '@/api/generated/schemas';
import type { LoginResultDto } from '@/api/generated/schemas';
import { problemOf, type Problem } from '@/lib/problems';
import { announceWelcome, forgetInvitation, markGoogleStarted, type AcceptedInvitation } from './invitationSession';
import type { InvitedAccount } from './InvitedSignIn';
import { loginErrorMessage } from './loginError';

/**
 * What the page is currently asking for. Mirrors the backend's `LoginStep`, plus
 * two states only the page has: back from Google and waiting for the verdict, and
 * a sign-in that cannot be completed any more and has to start over.
 */
export type LoginPhase =
  | 'credentials'
  | 'passwordChange'
  | 'additionalFactor'
  | 'googleReturn'
  | 'googleLink'
  | 'expired';

/** How the browser came back from Google. */
export type GoogleReturn =
  | { outcome: 'success'; intentId: string; intentToken: string }
  | { outcome: 'cancelled' | 'failed' };

/**
 * Reads the return trip off the query string, or null when this is not one.
 *
 * `provider` is ours, put there when the trip started; `id`, `token` and `error`
 * are what Zitadel appends.
 */
export function readGoogleReturn(search: string): GoogleReturn | null {
  const params = new URLSearchParams(search);
  if (params.get('provider') !== 'google') return null;

  const intentId = params.get('id');
  const intentToken = params.get('token');
  if (!params.get('error') && intentId && intentToken) {
    return { outcome: 'success', intentId, intentToken };
  }
  return { outcome: params.get('error') === 'access_denied' ? 'cancelled' : 'failed' };
}

/**
 * The one place the application leaves the SPA.
 *
 * A named seam rather than a bare `window.location.assign` because this is a
 * genuine boundary — the callback URL belongs to Zitadel and the router has no
 * say in it — and because a document navigation is the one thing a test cannot
 * observe any other way.
 */
export const navigation = {
  go: (url: string) => window.location.assign(url),
  replace: (url: string) => window.location.replace(url),
};

export type LoginState = {
  phase: LoginPhase;
  /** Server-side failure to show above the form. Field errors stay on the fields. */
  error: string | null;
  /** The same failure as the server named it, for a screen that acts on which one it is. */
  problem: Problem | null;
  submitting: boolean;
  /** True from the moment a callback URL is in hand: the page is on its way out. */
  redirecting: boolean;
  /** The address to link, in the `googleLink` phase. */
  email: string | null;
};

/**
 * Drives the sign-in state machine against our login proxy (ADR-0031).
 *
 * The success path deliberately ends in a full-page navigation rather than a
 * router transition: the callback URL belongs to Zitadel, which answers with a
 * redirect back to `/auth/callback?code=…`. From there the ordinary PKCE flow
 * takes over untouched — which is precisely why nothing downstream had to change.
 */
export function useLogin(
  authRequestId: string | null,
  googleReturn: GoogleReturn | null = null,
  /** The invitation being accepted, when the sign-in started from one (ADR-0042). */
  invitation: AcceptedInvitation | null = null,
) {
  const { t } = useTranslation();
  const [state, setState] = useState<LoginState>(() => ({
    phase: googleReturn?.outcome === 'success' ? 'googleReturn' : 'credentials',
    error:
      googleReturn?.outcome === 'cancelled'
        ? invitation
          ? t('auth.invitation.googleCancelled')
          : t('auth.login.googleCancelled')
        : googleReturn?.outcome === 'failed'
          ? invitation
            ? t('auth.invitation.googleFailed')
            : t('auth.login.googleFailed')
          : null,
    problem: null,
    submitting: false,
    redirecting: false,
    email: null,
  }));

  const apply = useCallback(
    ({ step, callbackUrl, email }: LoginResultDto) => {
      if (step === LoginStep.Completed && callbackUrl) {
        setState((s) => ({ ...s, submitting: false, error: null, problem: null, redirecting: true }));
        if (invitation) {
          forgetInvitation();
          announceWelcome({ organization: invitation.organization, level: invitation.level });
        }
        navigation.go(callbackUrl);
        return;
      }

      setState((s) => ({
        ...s,
        submitting: false,
        error: null,
        problem: null,
        email: email ?? null,
        phase:
          step === LoginStep.PasswordChangeRequired
            ? 'passwordChange'
            : step === LoginStep.AdditionalFactorRequired
              ? 'additionalFactor'
              : step === LoginStep.GoogleLinkRequired
                ? 'googleLink'
                : s.phase,
      }));
    },
    [invitation],
  );

  const fail = useCallback(
    (e: unknown) => {
      const problem = problemOf(e);
      const expired = problem?.code === ProblemCode.SignInExpired;
      setState((s) => ({
        ...s,
        submitting: false,
        error: loginErrorMessage(t, e),
        problem,
        // Expired: no form on this page can succeed any more. Any other refusal of
        // the return from Google leaves the password as the way in.
        phase: expired ? 'expired' : s.phase === 'googleReturn' ? 'credentials' : s.phase,
      }));
    },
    [t],
  );

  const run = useCallback(
    async (step: () => Promise<LoginResultDto>) => {
      setState((s) => ({ ...s, submitting: true, error: null }));
      try {
        apply(await step());
      } catch (e) {
        fail(e);
      }
    },
    [apply, fail],
  );

  const submitCredentials = useCallback(
    async (loginName: string, password: string) => {
      if (authRequestId) await run(() => loginLogin({ authRequestId, loginName, password }));
    },
    [authRequestId, run],
  );

  const submitNewPassword = useCallback(
    async (newPassword: string) => {
      if (authRequestId) await run(() => loginChangePassword({ authRequestId, newPassword }));
    },
    [authRequestId, run],
  );

  const linkGoogle = useCallback(
    async (password: string) => {
      if (authRequestId) await run(() => loginLinkGoogle({ authRequestId, password }));
    },
    [authRequestId, run],
  );

  const acceptInvitation = useCallback(
    async (account: InvitedAccount) => {
      if (authRequestId && invitation)
        await run(() => loginAcceptInvitation({ ...account, authRequestId, token: invitation.token }));
    },
    [authRequestId, invitation, run],
  );

  const startGoogle = useCallback(async () => {
    if (!authRequestId) return;
    setState((s) => ({ ...s, submitting: true, error: null, problem: null }));
    try {
      const { authUrl } = await loginStartGoogle({
        authRequestId,
        invitationToken: invitation?.token ?? null,
      });
      if (invitation) markGoogleStarted(invitation);
      if (authUrl) navigation.go(authUrl);
    } catch (e) {
      fail(e);
    }
  }, [authRequestId, invitation, fail]);

  // The browser's Back from Google may restore this page exactly as it was left,
  // spinner included.
  useEffect(() => {
    const onShow = (e: PageTransitionEvent) => {
      if (e.persisted) setState((s) => ({ ...s, submitting: false, redirecting: false }));
    };
    window.addEventListener('pageshow', onShow);
    return () => window.removeEventListener('pageshow', onShow);
  }, []);

  // Once per arrival. The ref outlives StrictMode's double effect, which would
  // otherwise present the same single-use intent twice.
  const returnHandled = useRef(false);
  useEffect(() => {
    if (!googleReturn || !authRequestId || returnHandled.current) return;
    returnHandled.current = true;

    // The token proves a Google sign-in: it does not stay in the address bar or in
    // the history. A reload then shows the ordinary form.
    window.history.replaceState(
      window.history.state,
      '',
      `${window.location.pathname}?authRequest=${encodeURIComponent(authRequestId)}`,
    );

    if (googleReturn.outcome === 'success') {
      const { intentId, intentToken } = googleReturn;
      loginCompleteGoogle({ authRequestId, intentId, intentToken }).then(apply, fail);
    }
  }, [googleReturn, authRequestId, apply, fail]);

  return { ...state, acceptInvitation, submitCredentials, submitNewPassword, startGoogle, linkGoogle };
}
