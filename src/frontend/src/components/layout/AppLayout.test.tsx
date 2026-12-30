import { describe, expect, it } from 'vitest';
import { screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  RouterProvider,
} from '@tanstack/react-router';

import { getMeGetMockHandler } from '@/api/generated/me/me.msw';
import { AppRole } from '@/api/generated/schemas/appRole';
import type { MeDto } from '@/api/generated/schemas/meDto';
import { announceWelcome, readWelcome } from '@/features/auth/invitationSession';
import { server } from '@/test/msw/server';
import { renderWithProviders } from '@/test/render';
import { AppLayout } from './AppLayout';

function renderAt(path: string, me: Partial<MeDto>) {
  server.use(
    getMeGetMockHandler({
      isAuthenticated: true,
      isMember: true,
      accessRole: AppRole.Viewer,
      name: 'Anna Blu',
      email: 'anna@example.com',
      tenantName: 'Acme s.r.l.',
      ...me,
    }),
  );
  const root = createRootRoute({ component: AppLayout });
  const page = createRoute({ getParentRoute: () => root, path, component: () => null });
  const router = createRouter({
    routeTree: root.addChildren([page]),
    history: createMemoryHistory({ initialEntries: [path] }),
  });
  // The registered router type is the application's; this one is a stand-in.
  renderWithProviders(<RouterProvider router={router as never} />);
}

describe('<AppLayout> header', () => {
  it.each(['/', '/settings'])('opens the breadcrumb with the tenant on %s', async (path) => {
    renderAt(path, {});

    const name = await screen.findByText('Acme s.r.l.');
    const first = within(name.closest('ol')!).getAllByRole('listitem')[0]!;
    expect(first).toContainElement(name);
    expect(within(first).getByText('AC')).toBeInTheDocument();
  });

  it('shows the signed-in person', async () => {
    renderAt('/', {});
    expect(await screen.findByText('Anna Blu')).toBeInTheDocument();
  });

  it('falls back to the address when the person has no name', async () => {
    renderAt('/', { name: '' });
    expect(await screen.findByText('anna@example.com')).toBeInTheDocument();
  });

  it('keeps the page crumbs when the tenant name is missing', async () => {
    renderAt('/settings', { tenantName: null });
    const user = await screen.findByText('Anna Blu');
    expect(within(user.closest('header')!).getByText('Impostazioni')).toBeInTheDocument();
  });
});

describe('<AppLayout> navigation and first entry', () => {
  it.each([
    [AppRole.Owner, true],
    [AppRole.Planner, false],
  ])('offers the users page to level %s: %s', async (accessRole, offered) => {
    renderAt('/', { accessRole });
    await screen.findByText('Anna Blu');
    expect(screen.queryByRole('link', { name: 'Utenti' }) !== null).toBe(offered);
  });

  it('greets whoever comes from an invitation, until they say they have read it', async () => {
    announceWelcome({ organization: 'Acme', level: AppRole.Viewer });
    renderAt('/', {});

    expect(await screen.findByText('Ciao Anna Blu, ora fai parte di Acme.')).toBeInTheDocument();
    expect(screen.getByText('Puoi consultare la pianificazione.')).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Ho capito' }));

    expect(screen.queryByText(/ora fai parte di/)).not.toBeInTheDocument();
    expect(readWelcome()).toBeNull();
  });
});
