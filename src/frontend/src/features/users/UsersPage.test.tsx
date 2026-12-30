import { useState } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { http, HttpResponse } from 'msw';
import { screen, waitFor, within } from '@testing-library/react';

import { getMeGetMockHandler } from '@/api/generated/me/me.msw';
import { getMembershipsGetAllMockHandler } from '@/api/generated/memberships/memberships.msw';
import { AppRole, InvitationMailState, type MembershipReadDto } from '@/api/generated/schemas';
import { seedRolesTeams } from '@/test/fixtures/rolesTeams';
import { server } from '@/test/msw/server';
import { renderWithProviders } from '@/test/render';
import { UsersPage } from './UsersPage';

const olga: MembershipReadDto = {
  id: 'm-olga', email: 'olga@x.it', displayName: 'Olga Blu', role: AppRole.Owner,
  isPending: false, isSelf: true, resourceId: null, resourceName: null, createdAt: '2026-12-01T08:00:00Z',
};
const marco: MembershipReadDto = {
  id: 'm-marco', email: 'marco@x.it', displayName: 'Marco Gialli', role: AppRole.Planner,
  isPending: false, isSelf: false, resourceId: 'r-bob', resourceName: 'Bob Bit', createdAt: '2026-12-02T08:00:00Z',
};
const invited: MembershipReadDto = {
  id: 'm-luca', email: 'luca@x.it', displayName: null, role: AppRole.Viewer, isPending: true, isSelf: false,
  resourceId: null, resourceName: null, invitationMail: InvitationMailState.Sent, createdAt: '2026-12-28T12:00:00Z',
};

function seed(members: MembershipReadDto[], maxMembers = 5) {
  seedRolesTeams();
  // A stand-in for the server: what a call changes is what the next read shows.
  const state = { members };
  server.use(getMembershipsGetAllMockHandler(() => ({ maxMembers, members: state.members })));
  return state;
}

function Page({ initial = null }: { initial?: string | null }) {
  const [openId, setOpenId] = useState<string | null>(initial);
  return <UsersPage openId={openId} onOpen={setOpenId} />;
}

const refusal = (code: string, args: object = {}) =>
  HttpResponse.json({ type: `urn:timesloth:problem:${code}`, status: 409, args }, { status: 409 });

const section = (name: string) => within(screen.getByRole('region', { name }));

describe('<UsersPage>', () => {
  it('keeps who is waiting above who is in, with the seats they take', async () => {
    seed([olga, marco, invited]);
    renderWithProviders(<Page />);

    expect(await screen.findByText('3 di 5')).toBeInTheDocument();
    expect(section('In attesa').getByText('1 invito, occupa già un posto')).toBeInTheDocument();
    expect(section('In attesa').getByText('Invito del 28 dicembre')).toBeInTheDocument();
    expect(section('In attesa').getByText('Mail inviata')).toBeInTheDocument();
    expect(section('Attivi').getByText('2 utenti')).toBeInTheDocument();
    expect(section('Attivi').getByText('Bob Bit')).toBeInTheDocument();
    // Nothing failed, few users: neither the card nor the search box.
    expect(screen.queryByText('mail non riuscite')).not.toBeInTheDocument();
    expect(screen.queryByPlaceholderText('Cerca per nome o indirizzo')).not.toBeInTheDocument();
  });

  it.each([
    ['alone', [olga], 5, /Hai 4 posti liberi/, true],
    ['full', [olga, marco], 2, /Hai usato tutti i 2 posti/, false],
    ['over the limit', [olga, marco, invited], 2, /devi prima liberare 2 posti/, false],
  ])('explains the seats when %s', async (_, members, max, sentence, canInvite) => {
    seed(members, max);
    renderWithProviders(<Page />);

    // The first words are in bold, in a node of their own.
    expect(await screen.findByText((_text, node) =>
      node?.className?.includes?.('ant-alert-title') === true && sentence.test(node.textContent ?? ''),
    )).toBeInTheDocument();
    const invite = screen.getByRole('button', { name: /Invita utente/ });
    if (canInvite) expect(invite).toBeEnabled();
    else expect(invite).toBeDisabled();
  });

  it('searches both sections once the list is long', async () => {
    const many = Array.from({ length: 7 }, (_, i) => ({ ...marco, id: `m-${i}`, displayName: `Utente ${i}`, email: `u${i}@x.it` }));
    seed([olga, invited, ...many], 20);
    const { user } = renderWithProviders(<Page />);

    const box = await screen.findByPlaceholderText('Cerca per nome o indirizzo');
    await user.type(box, 'luca');
    expect(screen.getByText('luca@x.it')).toBeInTheDocument();
    expect(screen.queryByText('Utente 1')).not.toBeInTheDocument();

    await user.clear(box);
    await user.type(box, 'zzz');
    expect(screen.getByText(/Nessun utente corrisponde a “zzz”/)).toBeInTheDocument();
  });

  it('says nobody lost access when the list cannot be read', async () => {
    seedRolesTeams();
    server.use(http.get('*/api/memberships', () => new HttpResponse(null, { status: 500 })));
    renderWithProviders(<Page />);

    expect(await screen.findByText('Non riusciamo a mostrare gli utenti.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Riprova' })).toBeInTheDocument();
  });

  it('is for Owners only', async () => {
    server.use(getMeGetMockHandler({ isMember: true, accessRole: AppRole.Planner }));
    renderWithProviders(<Page />);

    expect(await screen.findByText('Solo gli Owner vedono questa pagina.')).toBeInTheDocument();
  });
});

describe('the panel of a user', () => {
  it('saves level and person together, and only when something changed', async () => {
    const state = seed([olga, marco]);
    const sent = vi.fn();
    server.use(
      http.put('*/api/memberships/m-marco', async ({ request }) => {
        const body = (await request.json()) as { role: AppRole; resourceId: string };
        sent(body);
        state.members = [olga, { ...marco, ...body }];
        return HttpResponse.json(state.members[1]);
      }),
    );
    const { user } = renderWithProviders(<Page />);

    await user.click(await screen.findByRole('button', { name: 'Marco Gialli' }));
    const panel = within(await screen.findByRole('dialog'));
    expect(panel.queryByText('Modifiche non salvate')).not.toBeInTheDocument();

    await user.click(panel.getByRole('radio', { name: /^Owner/ }));
    expect(panel.getByText('Potrà gestire tutti gli utenti, compreso il tuo.')).toBeInTheDocument();
    await user.click(panel.getByRole('button', { name: 'Salva' }));

    expect(await screen.findByText('Modifiche salvate.')).toBeInTheDocument();
    expect(sent).toHaveBeenCalledWith({ role: AppRole.Owner, resourceId: 'r-bob' });
    await waitFor(() => expect(panel.queryByText('Modifiche non salvate')).not.toBeInTheDocument());
  });

  it('lets the only Owner change nothing but their person', async () => {
    seed([olga, marco]);
    renderWithProviders(<Page initial="m-olga" />);

    const panel = within(await screen.findByRole('dialog'));
    for (const level of panel.getAllByRole('radio')) expect(level).toBeDisabled();
    expect(panel.getByText(/e sei l’unico Owner/)).toBeInTheDocument();
    expect(panel.getByText(/deve sempre restare almeno un Owner/)).toBeInTheDocument();
    expect(panel.queryByRole('button', { name: 'Rimuovi utente' })).not.toBeInTheDocument();
    expect(panel.getByRole('combobox', { name: 'Persona collegata' })).toBeEnabled();
  });

  it('asks before removing, starting from the harmless button', async () => {
    const state = seed([olga, marco]);
    server.use(
      http.delete('*/api/memberships/m-marco', () => {
        state.members = [olga];
        return new HttpResponse(null, { status: 204 });
      }),
    );
    const { user } = renderWithProviders(<Page initial="m-marco" />);

    await user.click(await screen.findByRole('button', { name: 'Rimuovi utente' }));
    expect(await screen.findByText(/La persona collegata e la sua pianificazione restano/)).toBeInTheDocument();
    const confirm = screen.getAllByRole('dialog').at(-1)!;
    await waitFor(() => expect(within(confirm).getByRole('button', { name: 'Annulla' })).toHaveFocus());

    await user.click(within(confirm).getByRole('button', { name: 'Rimuovi utente' }));
    expect(await screen.findByText('Utente rimosso. Si è liberato un posto.')).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByText('Marco Gialli')).not.toBeInTheDocument());
  });

  it('explains the last Owner, and offers the fresh list', async () => {
    seed([olga, { ...marco, role: AppRole.Owner }]);
    server.use(http.put('*/api/memberships/m-marco', () => refusal('last-owner-required')));
    const { user } = renderWithProviders(<Page initial="m-marco" />);

    await user.click(await screen.findByRole('radio', { name: /^Viewer/ }));
    await user.click(screen.getByRole('button', { name: 'Salva' }));
    expect(await screen.findByText('Deve restare almeno un Owner.')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Aggiorna' }));
    expect(await screen.findByText('Elenco aggiornato.')).toBeInTheDocument();
  });
});

describe('the panel of an invite', () => {
  it('sends again a mail that did not leave', async () => {
    const state = seed([olga, { ...invited, invitationMail: InvitationMailState.Failed }]);
    server.use(
      http.post('*/api/memberships/m-luca/resend-invite', () => {
        state.members = [olga, { ...invited, invitationMail: InvitationMailState.Queued }];
        return HttpResponse.json(state.members[1]);
      }),
    );
    const { user } = renderWithProviders(<Page initial="m-luca" />);

    const panel = within(await screen.findByRole('dialog'));
    expect(await screen.findByText('mail non riuscite')).toBeInTheDocument();
    expect(panel.getByText('La mail non è partita.')).toBeInTheDocument();
    await user.click(panel.getByRole('button', { name: 'Invia di nuovo' }));

    expect(await screen.findByText('Mail in partenza.')).toBeInTheDocument();
    // One is waiting to leave: asking for another would add nothing.
    await waitFor(() => expect(panel.getByRole('button', { name: 'Invia di nuovo' })).toBeDisabled());
  });

  it('corrects the address, once it is an address', async () => {
    seed([olga, invited]);
    const sent = vi.fn();
    server.use(
      http.put('*/api/memberships/m-luca/email', async ({ request }) => {
        sent(await request.json());
        return HttpResponse.json(invited);
      }),
    );
    const { user } = renderWithProviders(<Page initial="m-luca" />);

    await user.click(await screen.findByRole('button', { name: 'Correggi' }));
    const field = screen.getByRole('textbox', { name: 'Indirizzo email' });
    expect(screen.getByRole('button', { name: 'Correggi e invia' })).toBeDisabled();
    await user.clear(field);
    await user.type(field, 'luca@');
    await user.click(screen.getByRole('button', { name: 'Correggi e invia' }));
    expect(screen.getByText(/Scrivi un indirizzo completo/)).toBeInTheDocument();
    expect(sent).not.toHaveBeenCalled();

    await user.type(field, 'azienda.it');
    await user.click(screen.getByRole('button', { name: 'Correggi e invia' }));
    expect(await screen.findByText('Indirizzo corretto. Il nuovo invito è in partenza.')).toBeInTheDocument();
    expect(sent).toHaveBeenCalledWith({ email: 'luca@azienda.it' });
  });
});

describe('inviting', () => {
  it('suggests the person with that address, links on request, and counts the seats left', async () => {
    const state = seed([olga], 2);
    const sent = vi.fn();
    server.use(
      http.post('*/api/memberships', async ({ request }) => {
        sent(await request.json());
        state.members = [olga, { ...invited, email: 'ada@x.it' }];
        return HttpResponse.json(state.members[1], { status: 201 });
      }),
    );
    const { user } = renderWithProviders(<Page />);

    await user.click(await screen.findByRole('button', { name: /Invita utente/ }));
    const panel = within(await screen.findByRole('dialog'));
    expect(panel.getByText('Dopo l’invio: 2 posti su 2.')).toBeInTheDocument();
    await user.type(panel.getByRole('textbox', { name: 'Indirizzo email' }), 'Ada@X.it');
    await user.click(await panel.findByRole('button', { name: 'Collega' }));
    expect(panel.queryByRole('button', { name: 'Collega' })).not.toBeInTheDocument();
    await user.click(panel.getByRole('button', { name: 'Invia invito' }));

    expect(await screen.findByText('Invito creato per Ada@X.it.')).toBeInTheDocument();
    expect(sent).toHaveBeenCalledWith({ email: 'Ada@X.it', role: AppRole.Viewer, resourceId: 'r-ada' });
    expect(screen.getByText(/^Hai usato tutti i posti\. Per invitare ancora/)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Invita un’altra persona' })).not.toBeInTheDocument();
  });

  it('leads to whoever already has that address', async () => {
    seed([olga, marco]);
    server.use(
      http.post('*/api/memberships', () =>
        refusal('membership-exists', { membershipId: 'm-marco', pending: false, name: 'Marco Gialli' }),
      ),
    );
    const { user } = renderWithProviders(<Page />);

    await user.click(await screen.findByRole('button', { name: /Invita utente/ }));
    await user.type(screen.getByRole('textbox', { name: 'Indirizzo email' }), 'marco@x.it{Enter}');
    await user.click(await screen.findByRole('button', { name: 'Apri Marco Gialli' }));

    expect(await screen.findByRole('button', { name: 'Rimuovi utente' })).toBeInTheDocument();
  });

  it('does not say why an address of another organization is refused', async () => {
    seed([olga]);
    server.use(http.post('*/api/memberships', () => refusal('invite-address-refused', { email: 'z@x.it' })));
    const { user } = renderWithProviders(<Page />);

    await user.click(await screen.findByRole('button', { name: /Invita utente/ }));
    await user.type(screen.getByRole('textbox', { name: 'Indirizzo email' }), 'z@x.it{Enter}');

    expect(await screen.findByText(/^Questo indirizzo non può essere invitato/)).toBeInTheDocument();
  });
});
