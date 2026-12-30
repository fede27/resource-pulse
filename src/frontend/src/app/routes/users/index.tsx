import { useNavigate, useSearch } from '@tanstack/react-router';

import { PageContainer } from '@/components/layout/PageContainer';
import { UsersPage } from '@/features/users/UsersPage';

/** `/users?user=…` opens that user: the person panel of "Ruoli e team" links here. */
export type UsersSearch = { user?: string };

export function UsersRoutePage() {
  const { user } = useSearch({ strict: false }) as UsersSearch;
  const navigate = useNavigate();

  return (
    <PageContainer>
      <UsersPage
        openId={user ?? null}
        onOpen={(id) => void navigate({ to: '/users', search: id ? { user: id } : {}, replace: true })}
      />
    </PageContainer>
  );
}
