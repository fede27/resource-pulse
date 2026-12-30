import { StrictMode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { http, HttpResponse } from 'msw';
import { screen, waitFor } from '@testing-library/react';

import {
  getLoginCompleteGoogleMockHandler,
  getLoginGetSignInOptionsMockHandler,
  getLoginLinkGoogleMockHandler,
  getLoginLoginMockHandler,
  getLoginStartGoogleMockHandler,
} from '@/api/generated/login/login.msw';
import { LoginStep } from '@/api/generated/schemas';
import { server } from '@/test/msw/server';
import { renderWithProviders } from '@/test/render';

// The page reads `isOidcConfigured` to decide whether it has any business being
// on screen at all, and the test environment has no VITE_OIDC_* variables (the
// FakeAuth dev loop is the default). Pin it, and capture `startSignInRedirect` so
// the "arrived without an authorization request" branch is observable.
const startSignInRedirect = vi.fn();
vi.mock('@/auth/config', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/auth/config')>()),
  isOidcConfigured: true,
  startSignInRedirect: (returnTo: string) => startSignInRedirect(returnTo),
}));

const { LoginPage } = await import('./LoginPage');
const { navigation } = await import('./useLogin');

const AUTH_REQUEST_ID = 'V2_test_auth_request';

/** Puts the page on the URL Zitadel would have redirected to. */
function arriveFromZitadel(query = `?authRequest=${AUTH_REQUEST_ID}`) {
  window.history.replaceState({}, '', `/login${query}`);
}

async function signIn(user: ReturnType<typeof renderWithProviders>['user']) {
  await user.type(screen.getByLabelText('Email o nome utente'), 'tizio@azienda.it');
  await user.type(screen.getByLabelText('Password'), 'hunter2');
  await user.click(screen.getByRole('button', { name: /^Accedi$/ }));
}

/** A refusal as the server sends it (ADR-0037). */
const refusal = (code: string, args: Record<string, unknown> = {}) =>
  HttpResponse.json({ type: `urn:timesloth:problem:${code}`, status: 409, args }, { status: 409 });

describe('LoginPage', () => {
  beforeEach(() => {
    server.use(getLoginGetSignInOptionsMockHandler({ google: true }));
    startSignInRedirect.mockClear();
    vi.spyOn(navigation, 'go').mockImplementation(() => {});
    vi.spyOn(navigation, 'replace').mockImplementation(() => {});
    arriveFromZitadel();
  });

  afterEach(() => vi.restoreAllMocks());

  it('renders the sign-in form with Google and no Microsoft', async () => {
    renderWithProviders(<LoginPage />);

    expect(await screen.findByText('Bentornato. Inserisci le tue credenziali per continuare.'))
      .toBeInTheDocument();
    expect(await screen.findByRole('button', { name: /Continua con Google/ })).toBeEnabled();
    expect(screen.getByRole('link', { name: 'Password dimenticata?' })).toHaveAttribute('href', '/login/forgot');
    // Not planned yet, so not promised either.
    expect(screen.queryByRole('button', { name: /Microsoft/ })).not.toBeInTheDocument();
  });

  // The completed step is the only one that navigates, and it navigates the whole
  // document: the callback URL belongs to Zitadel, not to our router.
  it('follows the callback URL once the credentials are accepted', async () => {
    server.use(
      getLoginLoginMockHandler({
        step: LoginStep.Completed,
        callbackUrl: 'http://localhost:8080/callback?code=abc',
      }),
    );

    const { user } = renderWithProviders(<LoginPage />);
    await signIn(user);

    await waitFor(() =>
      expect(navigation.go).toHaveBeenCalledWith('http://localhost:8080/callback?code=abc'),
    );
  });

  // A first sign-in against a real Zitadel user always lands here, so it must be a
  // step rather than an error.
  it('asks for a new password when Zitadel demands the change', async () => {
    server.use(getLoginLoginMockHandler({ step: LoginStep.PasswordChangeRequired }));

    const { user } = renderWithProviders(<LoginPage />);
    await signIn(user);

    expect(await screen.findByText('Aggiorna la password')).toBeInTheDocument();
    expect(screen.getByLabelText('Nuova password')).toBeInTheDocument();
    // Federated sign-in disappears mid-flow: taking it now would throw away the
    // password the user has already proved.
    expect(screen.queryByRole('button', { name: /Continua con Google/ })).not.toBeInTheDocument();
  });

  // Honest dead end rather than a spinner that never resolves.
  it('explains a factor it cannot handle instead of failing silently', async () => {
    server.use(getLoginLoginMockHandler({ step: LoginStep.AdditionalFactorRequired }));

    const { user } = renderWithProviders(<LoginPage />);
    await signIn(user);

    expect(await screen.findByText('Verifica aggiuntiva non supportata')).toBeInTheDocument();
  });

  // One sentence for every credential failure — the server never tells the page
  // whether the account exists, and the page must not invent the difference.
  it("shows one sentence when the credentials are refused", async () => {
    server.use(
      http.post('*/api/auth/login', () => refusal('invalid-credentials')),
    );

    const { user } = renderWithProviders(<LoginPage />);
    await signIn(user);

    expect(await screen.findByText('Email o password non corretti.')).toBeInTheDocument();
  });

  it('refuses to submit an empty form', async () => {
    const { user } = renderWithProviders(<LoginPage />);

    await user.click(screen.getByRole('button', { name: /^Accedi$/ }));

    expect(await screen.findByText('Inserisci email o nome utente.')).toBeInTheDocument();
    expect(screen.getByText('Inserisci la password.')).toBeInTheDocument();
  });

  // A bookmark or a reload after the id was spent: nothing can be completed, so
  // the page asks the identity provider for a fresh authorization request rather
  // than sitting on a form that cannot work.
  it('asks for an authorization request when it was opened without one', async () => {
    arriveFromZitadel('');

    renderWithProviders(<LoginPage />);

    await waitFor(() => expect(startSignInRedirect).toHaveBeenCalledWith('/'));
    expect(screen.queryByLabelText('Password')).not.toBeInTheDocument();
  });

  it('starts over when the authorization request is spent', async () => {
    server.use(http.post('*/api/auth/login', () => refusal('sign-in-expired')));

    const { user } = renderWithProviders(<LoginPage />);
    await signIn(user);

    expect(await screen.findByText('Accesso scaduto')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Ricomincia l’accesso' })).toHaveAttribute('href', '/login');
  });

  describe('with Google', () => {
    const RETURN = `?authRequest=${AUTH_REQUEST_ID}&provider=google&id=int1&token=tok1`;

    it('offers nothing where Google is not configured', async () => {
      const asked = vi.fn();
      server.use(
        http.get('*/api/auth/sign-in-options', () => {
          asked();
          return HttpResponse.json({ google: false });
        }),
      );

      renderWithProviders(<LoginPage />);

      await waitFor(() => expect(asked).toHaveBeenCalled());
      expect(screen.queryByText('oppure continua con')).not.toBeInTheDocument();
      expect(screen.queryByRole('button', { name: /Google/ })).not.toBeInTheDocument();
    });

    it('leaves for the address the server gives', async () => {
      server.use(getLoginStartGoogleMockHandler({ authUrl: 'https://accounts.google.test/o' }));

      const { user } = renderWithProviders(<LoginPage />);
      await user.click(await screen.findByRole('button', { name: /Continua con Google/ }));

      await waitFor(() => expect(navigation.go).toHaveBeenCalledWith('https://accounts.google.test/o'));
    });

    // The intent is good for one session: StrictMode's second effect must not
    // spend it again. And its token must not stay in the address bar.
    it('completes the return once, and takes the token out of the address', async () => {
      const bodies: unknown[] = [];
      server.use(
        http.post('*/api/auth/google/complete', async ({ request }) => {
          bodies.push(await request.json());
          return HttpResponse.json({ step: LoginStep.Completed, callbackUrl: 'http://z.test/cb' });
        }),
      );
      arriveFromZitadel(RETURN);

      renderWithProviders(
        <StrictMode>
          <LoginPage />
        </StrictMode>,
      );

      await waitFor(() => expect(navigation.go).toHaveBeenCalledWith('http://z.test/cb'));
      expect(bodies).toEqual([
        { authRequestId: AUTH_REQUEST_ID, intentId: 'int1', intentToken: 'tok1' },
      ]);
      expect(window.location.search).toBe(`?authRequest=${AUTH_REQUEST_ID}`);
      expect(screen.queryByLabelText('Password')).not.toBeInTheDocument();
    });

    it('goes back to the form when the user cancels at Google', async () => {
      arriveFromZitadel(
        `?authRequest=${AUTH_REQUEST_ID}&provider=google&error=access_denied&error_description=x&id=`,
      );

      renderWithProviders(<LoginPage />);

      expect(await screen.findByText(/Accesso con Google annullato/)).toBeInTheDocument();
      expect(screen.getByLabelText('Password')).toBeInTheDocument();
      expect(window.location.search).toBe(`?authRequest=${AUTH_REQUEST_ID}`);
    });

    it('asks for the password once to link an existing account', async () => {
      server.use(
        getLoginCompleteGoogleMockHandler({
          step: LoginStep.GoogleLinkRequired,
          email: 'anna@azienda.it',
        }),
        getLoginLinkGoogleMockHandler({ step: LoginStep.Completed, callbackUrl: 'http://z.test/cb' }),
      );
      arriveFromZitadel(RETURN);

      const { user } = renderWithProviders(<LoginPage />);

      expect(
        await screen.findByText(
          'Per usare Google con anna@azienda.it, inserisci una volta la password di questo account.',
        ),
      ).toBeInTheDocument();
      expect(screen.getByRole('link', { name: 'Password dimenticata?' })).toBeInTheDocument();
      expect(screen.getByRole('link', { name: /Contatta l'amministratore/ })).toBeInTheDocument();
      // It would contradict the sentence above.
      expect(screen.queryByText(/Non hai un account/)).not.toBeInTheDocument();

      await user.type(screen.getByLabelText('Password'), 'hunter2');
      await user.click(screen.getByRole('button', { name: 'Collega Google e accedi' }));
      await waitFor(() => expect(navigation.go).toHaveBeenCalledWith('http://z.test/cb'));
    });

    it('stays on the link step after a wrong password', async () => {
      server.use(
        getLoginCompleteGoogleMockHandler({ step: LoginStep.GoogleLinkRequired, email: 'a@b.it' }),
        http.post('*/api/auth/google/link', () => refusal('invalid-credentials')),
      );
      arriveFromZitadel(RETURN);

      const { user } = renderWithProviders(<LoginPage />);
      await user.type(await screen.findByLabelText('Password'), 'nope');
      await user.click(screen.getByRole('button', { name: 'Collega Google e accedi' }));

      expect(await screen.findByText('Email o password non corretti.')).toBeInTheDocument();
      expect(screen.getByRole('button', { name: 'Collega Google e accedi' })).toBeInTheDocument();
    });

    it('explains a refused account and leaves the password as the way in', async () => {
      server.use(
        http.post('*/api/auth/google/complete', () =>
          refusal('google-account-not-linkable', { email: 'fede@azienda.it' }),
        ),
      );
      arriveFromZitadel(RETURN);

      renderWithProviders(<LoginPage />);

      expect(await screen.findByText(/Esiste già un account con fede@azienda.it/)).toBeInTheDocument();
      expect(screen.getByLabelText('Email o nome utente')).toBeInTheDocument();
    });

    it('starts over when the return has already been used', async () => {
      server.use(http.post('*/api/auth/google/complete', () => refusal('sign-in-expired')));
      arriveFromZitadel(RETURN);

      renderWithProviders(<LoginPage />);

      expect(await screen.findByText('Accesso scaduto')).toBeInTheDocument();
    });
  });
});
