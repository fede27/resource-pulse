import { describe, expect, it, vi } from 'vitest';
import { http, HttpResponse } from 'msw';
import { screen, waitFor } from '@testing-library/react';

import { getMeGetMockHandler } from '@/api/generated/me/me.msw';
import { getMembershipsGetAllMockHandler } from '@/api/generated/memberships/memberships.msw';
import { AppRole, type MembershipReadDto } from '@/api/generated/schemas';
import { rolesTeamsPeople, seedRolesTeams } from '@/test/fixtures/rolesTeams';
import { server } from '@/test/msw/server';
import { renderWithProviders } from '@/test/render';
import { PersonInspector } from './PersonInspector';

const ada = { ...rolesTeamsPeople[0]!, availableFrom: '2026-01-01', availableUntil: '2027-06-30' };

function open(members: MembershipReadDto[] = [], maxMembers = 5) {
  seedRolesTeams();
  server.use(getMembershipsGetAllMockHandler({ maxMembers, members }));
  return renderWithProviders(
    <PersonInspector person={ada} roles={[]} teams={[]} tags={[]} onDeleted={() => {}} />,
  );
}

describe('<PersonInspector>', () => {
  // The PUT replaces the person: until 2026-12-30 changing a name erased these dates.
  it('keeps the availability when the name changes', async () => {
    const sent = vi.fn();
    const { user } = open();
    server.use(
      http.put('*/api/resources/r-ada', async ({ request }) => {
        sent(await request.json());
        return HttpResponse.json(ada);
      }),
    );

    await user.click(screen.getByText('Ada Lovelace'));
    await user.type(screen.getByDisplayValue('Ada Lovelace'), ' King{Enter}');

    await waitFor(() =>
      expect(sent).toHaveBeenCalledWith(
        expect.objectContaining({ name: 'Ada Lovelace King', availableFrom: '2026-01-01', availableUntil: '2027-06-30' }),
      ),
    );
  });

  it('invites the person with their address already there', async () => {
    const { user } = open();
    await user.click(await screen.findByRole('button', { name: 'Invita in TimeSloth' }));
    expect(await screen.findByRole('textbox', { name: 'Indirizzo email' })).toHaveValue('ada@x.it');
  });

  it('shows the user they are, or the one with their address', async () => {
    const user = { id: 'm', email: 'ADA@x.it', displayName: 'Ada L.', role: AppRole.Planner, isPending: false };
    const first = open([{ ...user, resourceId: 'r-ada' }]);
    expect(await screen.findByText('Può entrare come Planner.')).toBeInTheDocument();
    first.unmount();

    open([{ ...user, resourceId: null }]);
    expect(await screen.findByText(/non è collegato a questa persona/)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Invita in TimeSloth' })).not.toBeInTheDocument();
  });

  it('says nothing about access to whoever is not an Owner', async () => {
    seedRolesTeams();
    const asked = vi.fn();
    server.use(
      getMeGetMockHandler({ isMember: true, accessRole: AppRole.Planner }),
      http.get('*/api/memberships', () => {
        asked();
        return new HttpResponse(null, { status: 403 });
      }),
    );
    renderWithProviders(<PersonInspector person={ada} roles={[]} teams={[]} tags={[]} onDeleted={() => {}} />);

    expect(await screen.findByText('Ada Lovelace')).toBeInTheDocument();
    expect(screen.queryByText('Accesso a TimeSloth')).not.toBeInTheDocument();
    expect(asked).not.toHaveBeenCalled();
  });
});
