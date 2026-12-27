import { afterEach, describe, expect, it, vi } from 'vitest';
import { http, HttpResponse } from 'msw';
import { screen } from '@testing-library/react';

import { getLoginGetPasswordPolicyMockHandler } from '@/api/generated/login/login.msw';
import { server } from '@/test/msw/server';
import { renderWithProviders } from '@/test/render';
import { ForgotPasswordPage } from './ForgotPasswordPage';
import { LoginHelpPage } from './LoginHelpPage';
import { ResetPasswordPage } from './ResetPasswordPage';

const refuse = (code: string, args: object = {}) =>
  http.post('*/api/auth/password-reset', () =>
    HttpResponse.json(
      { status: 409, type: `urn:timesloth:problem:${code}`, detail: 'English', args },
      { status: 409 },
    ),
  );

afterEach(() => window.history.replaceState({}, '', '/'));

describe('ForgotPasswordPage', () => {
  it('asks for the login name and answers without confirming the account', async () => {
    const sent = vi.fn();
    server.use(
      http.post('*/api/auth/password-forgot', async ({ request }) => {
        sent(await request.json());
        return new HttpResponse(null, { status: 202 });
      }),
    );

    const { user } = renderWithProviders(<ForgotPasswordPage />);
    await user.type(screen.getByLabelText('Email o nome utente'), 'anna');
    await user.click(screen.getByRole('button', { name: 'Mandami il link' }));

    expect(await screen.findByText(/^Se l’utente esiste, ti abbiamo mandato una mail/)).toBeInTheDocument();
    expect(sent).toHaveBeenCalledWith({ loginName: 'anna' });
    // The way out for somebody who cannot read that mail.
    expect(screen.getByRole('link', { name: "Contatta l'amministratore" })).toHaveAttribute('href', '/login/help');
  });
});

describe('ResetPasswordPage', () => {
  async function openAndSubmit(password = 'New-Pass12!') {
    window.history.replaceState({}, '', '/login/reset?userId=u1&code=ABC123');
    const { user } = renderWithProviders(<ResetPasswordPage />);
    await user.type(screen.getByLabelText('Nuova password'), password);
    await user.type(screen.getByLabelText('Conferma password'), password);
    await user.click(screen.getByRole('button', { name: 'Salva la password' }));
  }

  it('sends the code from the link and leads back to a fresh sign-in', async () => {
    const sent = vi.fn();
    server.use(
      http.post('*/api/auth/password-reset', async ({ request }) => {
        sent(await request.json());
        return new HttpResponse(null, { status: 204 });
      }),
    );

    await openAndSubmit();

    expect(await screen.findByText('Password aggiornata')).toBeInTheDocument();
    expect(sent).toHaveBeenCalledWith({ userId: 'u1', code: 'ABC123', newPassword: 'New-Pass12!' });
    expect(screen.getByRole('link', { name: 'Accedi' })).toHaveAttribute('href', '/login');
  });

  // The provider's rules, whatever they are: only the ones it enforces are listed.
  it('lists the rules the identity provider enforces', async () => {
    server.use(
      getLoginGetPasswordPolicyMockHandler({
        minLength: 12,
        requiresUppercase: true,
        requiresLowercase: false,
        requiresNumber: false,
        requiresSymbol: false,
      }),
    );
    window.history.replaceState({}, '', '/login/reset?userId=u1&code=ABC123');
    renderWithProviders(<ResetPasswordPage />);

    expect(await screen.findByText('almeno 12 caratteri')).toBeInTheDocument();
    expect(screen.getAllByRole('listitem')).toHaveLength(2);
  });

  // The code is still good after a refused password, so the form must survive it.
  it('says which rule refused the password and lets the user try again', async () => {
    server.use(refuse('password-rejected', { reason: 'uppercase' }));

    await openAndSubmit();

    expect(await screen.findByText(/manca una lettera maiuscola non accentata/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Salva la password' })).toBeEnabled();
  });

  it('offers a new link when this one is spent', async () => {
    server.use(refuse('password-reset-link-invalid'));

    await openAndSubmit();

    expect(await screen.findByText('Questo link non è più valido')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Richiedi un nuovo link' })).toHaveAttribute('href', '/login/forgot');
  });

  it('treats a link without its parameters as a dead one', () => {
    window.history.replaceState({}, '', '/login/reset?userId=u1');
    renderWithProviders(<ResetPasswordPage />);

    expect(screen.getByText('Questo link non è più valido')).toBeInTheDocument();
    expect(screen.queryByLabelText('Nuova password')).not.toBeInTheDocument();
  });
});

describe('LoginHelpPage', () => {
  it('leads back to the sign-in', () => {
    renderWithProviders(<LoginHelpPage />);
    expect(screen.getByRole('link', { name: 'Torna all’accesso' })).toHaveAttribute('href', '/login');
  });
});
