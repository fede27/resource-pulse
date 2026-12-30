import { StrictMode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { http, HttpResponse } from 'msw';
import { screen, waitFor } from '@testing-library/react';

import {
  getLoginCompleteGoogleMockHandler,
  getLoginGetPasswordPolicyMockHandler,
  getLoginGetSignInOptionsMockHandler,
  getLoginOpenInvitationMockHandler,
} from '@/api/generated/login/login.msw';
import { AppRole, LoginStep } from '@/api/generated/schemas';
import { server } from '@/test/msw/server';
import { renderWithProviders } from '@/test/render';
import { readInvitation, readWelcome } from './invitationSession';

const startSignInRedirect = vi.fn();
vi.mock('@/auth/config', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/auth/config')>()),
  isOidcConfigured: true,
  startSignInRedirect: (returnTo: string) => startSignInRedirect(returnTo),
}));

const { InvitationPage } = await import('./InvitationPage');
const { LoginPage } = await import('./LoginPage');
const { navigation } = await import('./useLogin');

const refusal = (code: string, args: object = {}) =>
  HttpResponse.json({ type: `urn:timesloth:problem:${code}`, status: 409, args }, { status: 409 });

const at = (path: string) => window.history.replaceState({}, '', path);
const invitation = { organization: 'Acme', email: 'anna@acme.it', role: AppRole.Planner, hasAccount: false };
const accepting = (choice: string) =>
  window.sessionStorage.setItem(
    'timesloth.invitation',
    JSON.stringify({ token: 'tok', choice, organization: 'Acme', email: 'anna@acme.it', level: AppRole.Planner }),
  );

beforeEach(() => {
  server.use(
    getLoginGetSignInOptionsMockHandler({ google: true }),
    getLoginGetPasswordPolicyMockHandler({ minLength: 8, requiresUppercase: false, requiresLowercase: false, requiresNumber: false, requiresSymbol: false }),
    getLoginOpenInvitationMockHandler(invitation),
  );
  startSignInRedirect.mockClear();
  vi.spyOn(navigation, 'go').mockImplementation(() => {});
  vi.spyOn(navigation, 'replace').mockImplementation(() => {});
  at('/login/invite#tok');
});

afterEach(() => {
  vi.restoreAllMocks();
  window.sessionStorage.clear();
  at('/');
});

describe('<InvitationPage>', () => {
  it('says where, with which address and to do what, then takes the choice along', async () => {
    const { user } = renderWithProviders(<InvitationPage />);

    expect(await screen.findByText('Entra in Acme')).toBeInTheDocument();
    expect(screen.getByText(/Potrai consultare e modificare la pianificazione/)).toBeInTheDocument();
    expect(screen.getByText('anna@acme.it')).toBeInTheDocument();
    expect(await screen.findByRole('button', { name: /Continua con Google/ })).toBeEnabled();

    await user.click(screen.getByRole('button', { name: 'Scegli una password' }));
    expect(startSignInRedirect).toHaveBeenCalledWith('/');
    expect(readInvitation()).toEqual({
      token: 'tok', choice: 'password', organization: 'Acme', email: 'anna@acme.it', level: AppRole.Planner,
    });
  });

  it('sends whoever has an account to the ordinary sign-in', async () => {
    server.use(getLoginOpenInvitationMockHandler({ ...invitation, hasAccount: true }));
    renderWithProviders(<InvitationPage />);

    expect(await screen.findByText('Hai già un accesso')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Vai all’accesso' })).toHaveAttribute('href', '/login');
    expect(screen.queryByRole('button', { name: 'Scegli una password' })).not.toBeInTheDocument();
  });

  it.each([
    ['invitation-link-invalid', 'Questo invito non è più valido'],
    ['invitation-link-expired', 'Questo link è scaduto'],
    ['invitation-link-used', 'Hai già accettato questo invito'],
  ])('explains a link refused as %s', async (code, title) => {
    server.use(
      http.post('*/api/auth/invitation', () => refusal(code, { organization: 'Acme', email: 'anna@acme.it' })),
    );
    renderWithProviders(<InvitationPage />);
    expect(await screen.findByText(title)).toBeInTheDocument();
  });
});

describe('<LoginPage> from an invitation', () => {
  it('creates the account and goes in without asking for the password again', async () => {
    accepting('password');
    at('/login?authRequest=ar1');
    const sent = vi.fn();
    server.use(
      http.post('*/api/auth/invitation/accept', async ({ request }) => {
        sent(await request.json());
        return HttpResponse.json({ step: LoginStep.Completed, callbackUrl: 'https://idp/cb' });
      }),
    );
    const { user } = renderWithProviders(<LoginPage />);

    expect(await screen.findByText('Crea il tuo accesso')).toBeInTheDocument();
    await user.type(screen.getByLabelText('Nome'), 'Anna');
    await user.type(screen.getByLabelText('Cognome'), 'Neri');
    await user.type(screen.getByLabelText('Password'), 'New-Pass12');
    await user.type(screen.getByLabelText('Conferma password'), 'New-Pass12');
    await user.click(screen.getByRole('button', { name: 'Crea l’accesso ed entra' }));

    await waitFor(() => expect(navigation.go).toHaveBeenCalledWith('https://idp/cb'));
    expect(sent).toHaveBeenCalledWith({
      authRequestId: 'ar1', token: 'tok', givenName: 'Anna', familyName: 'Neri', password: 'New-Pass12',
    });
    expect(readInvitation()).toBeNull();
    expect(readWelcome()).toEqual({ organization: 'Acme', level: AppRole.Planner });
  });

  it('keeps the form when the password is refused', async () => {
    accepting('password');
    at('/login?authRequest=ar1');
    server.use(http.post('*/api/auth/invitation/accept', () => refusal('password-rejected', { reason: 'number' })));
    const { user } = renderWithProviders(<LoginPage />);

    await user.type(await screen.findByLabelText('Nome'), 'Anna');
    await user.type(screen.getByLabelText('Cognome'), 'Neri');
    await user.type(screen.getByLabelText('Password'), 'pw');
    await user.type(screen.getByLabelText('Conferma password'), 'pw');
    await user.click(screen.getByRole('button', { name: 'Crea l’accesso ed entra' }));

    expect(await screen.findByText(/manca un numero/)).toBeInTheDocument();
    expect(screen.getByLabelText('Nome')).toHaveValue('Anna');
  });

  it('goes straight to Google, once, saying which invitation it is for', async () => {
    accepting('google');
    at('/login?authRequest=ar1');
    const sent = vi.fn();
    server.use(
      http.post('*/api/auth/google/start', async ({ request }) => {
        sent(await request.json());
        return HttpResponse.json({ authUrl: 'https://google/o' });
      }),
    );
    renderWithProviders(<StrictMode><LoginPage /></StrictMode>);

    await waitFor(() => expect(navigation.go).toHaveBeenCalledWith('https://google/o'));
    expect(sent).toHaveBeenCalledTimes(1);
    expect(sent).toHaveBeenCalledWith({ authRequestId: 'ar1', invitationToken: 'tok' });
    // Coming back must not send them off again by itself.
    expect(readInvitation()?.choice).toBe('googleStarted');
  });

  it('names both addresses when Google was used with another one', async () => {
    accepting('googleStarted');
    at('/login?authRequest=ar1&provider=google&id=i&token=t');
    server.use(
      http.post('*/api/auth/google/complete', () =>
        refusal('invitation-address-mismatch', { invited: 'anna@acme.it', used: 'anna@gmail.com' }),
      ),
    );
    renderWithProviders(<LoginPage />);

    expect(await screen.findByText('Hai usato un altro indirizzo')).toBeInTheDocument();
    expect(screen.getByText('anna@gmail.com')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Riprova con l’indirizzo giusto' })).toBeEnabled();
  });

  it('greets after Google too, and offers the way back when it was cancelled', async () => {
    accepting('googleStarted');
    at('/login?authRequest=ar1&provider=google&error=access_denied');
    const first = renderWithProviders(<LoginPage />);
    expect(await screen.findByText(/torna all’invito e scegli una password/)).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Torna all’invito' })).toHaveAttribute('href', '/login/invite#tok');
    first.unmount();

    at('/login?authRequest=ar1&provider=google&id=i&token=t');
    server.use(getLoginCompleteGoogleMockHandler({ step: LoginStep.Completed, callbackUrl: 'https://idp/cb' }));
    renderWithProviders(<LoginPage />);
    await waitFor(() => expect(navigation.go).toHaveBeenCalledWith('https://idp/cb'));
    expect(readWelcome()?.organization).toBe('Acme');
  });

  // Somebody else signing in from the same tab is not accepting anything.
  it('forgets the invitation when the sign-in is opened on its own', async () => {
    accepting('password');
    at('/login');
    renderWithProviders(<LoginPage />);

    await waitFor(() => expect(startSignInRedirect).toHaveBeenCalled());
    expect(readInvitation()).toBeNull();
  });
});
