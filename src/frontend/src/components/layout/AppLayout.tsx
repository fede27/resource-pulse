import { useState } from 'react';
import { Avatar, Badge, Breadcrumb, Button, Dropdown, Layout, Space } from 'antd';
import {
  BellOutlined,
  MenuFoldOutlined,
  MenuUnfoldOutlined,
  UserOutlined,
} from '@ant-design/icons';
import { Outlet, useRouterState } from '@tanstack/react-router';
import { useTranslation } from 'react-i18next';
import type { TFunction } from 'i18next';
import { useMeGet } from '@/api/generated/me/me';
import { AccessGate } from '@/auth/AccessGate';
import { DevRoleSwitcher } from '@/auth/DevRoleSwitcher';
import { WelcomeNotice } from '@/features/auth/WelcomeNotice';
import { AppSidebar } from './AppSidebar';
import { LanguageSwitcher } from './LanguageSwitcher';
import { TenantBadge } from './TenantBadge';
import { useStyles } from './AppLayout.styles';

const { Header, Content } = Layout;

export function AppLayout() {
  return (
    // The gate wraps the WHOLE shell, not just the content: rendering navigation
    // and page chrome around a "you have no access" panel would advertise an
    // application the visitor cannot reach.
    <AccessGate>
      <AppShell />
    </AccessGate>
  );
}

function AppShell() {
  const { t } = useTranslation();
  const { styles } = useStyles();
  const { location } = useRouterState();
  const [collapsed, setCollapsed] = useState(false);
  // Already loaded: AccessGate renders the shell only once /api/me has answered.
  const { data: me } = useMeGet();
  const crumbs = [
    ...(me?.tenantName ? [{ title: <TenantBadge name={me.tenantName} /> }] : []),
    ...resolveBreadcrumb(location.pathname, t).map((title) => ({ title })),
  ];

  return (
    <Layout className={styles.shell}>
      <AppSidebar collapsed={collapsed} />
      <Layout className={styles.body}>
        <Header className={styles.header}>
          <Space size={8}>
            <Button
              type="text"
              icon={collapsed ? <MenuUnfoldOutlined /> : <MenuFoldOutlined />}
              onClick={() => setCollapsed((v) => !v)}
              aria-label={collapsed ? t('common.expandMenu') : t('common.collapseMenu')}
            />
            <Breadcrumb items={crumbs} className={styles.breadcrumb} />
          </Space>
          <Space size={12} align="center">
            <DevRoleSwitcher />
            <LanguageSwitcher />
            <span className={styles.divider} />
            <Badge count={0} size="small">
              <Button
                type="text"
                shape="circle"
                icon={<BellOutlined className={styles.bellIcon} />}
                aria-label={t('common.notifications')}
              />
            </Badge>
            <span className={styles.divider} />
            <Dropdown
              placement="bottomRight"
              menu={{
                items: [
                  { key: 'profile', label: t('common.profile') },
                  { key: 'prefs', label: t('common.preferences') },
                  { type: 'divider' },
                  { key: 'logout', label: t('common.logout'), danger: true },
                ],
              }}
            >
              <Space size={8} className={styles.user}>
                <Avatar size={32} icon={<UserOutlined />} className={styles.avatar} />
                <span className={styles.userName}>{me?.name || me?.email}</span>
              </Space>
            </Dropdown>
          </Space>
        </Header>
        <Content className={styles.content}>
          <WelcomeNotice />
          <Outlet />
        </Content>
      </Layout>
    </Layout>
  );
}

function resolveBreadcrumb(pathname: string, t: TFunction): string[] {
  if (pathname === '/' || pathname === '') return [t('breadcrumb.dashboard')];
  if (pathname.startsWith('/people'))
    return [t('breadcrumb.planning'), t('breadcrumb.people')];
  if (pathname.startsWith('/projects'))
    return [t('breadcrumb.planning'), t('breadcrumb.projects')];
  if (pathname.startsWith('/roles-teams'))
    return [t('nav.groupManagement'), t('nav.rolesTeams')];
  if (pathname.startsWith('/time-config'))
    return [t('breadcrumb.configuration'), t('breadcrumb.timeConfig')];
  if (pathname.startsWith('/users'))
    return [t('breadcrumb.configuration'), t('nav.users')];
  if (pathname.startsWith('/settings'))
    return [t('breadcrumb.configuration'), t('nav.settings')];
  return [pathname];
}
