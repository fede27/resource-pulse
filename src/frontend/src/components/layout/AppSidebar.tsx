import { useMemo } from 'react';
import { Layout, Menu } from 'antd';
import { Link, useRouterState, useNavigate } from '@tanstack/react-router';
import {
  ClockCircleOutlined,
  FolderOutlined,
  IdcardOutlined,
  PieChartOutlined,
  SettingOutlined,
  TeamOutlined,
  UserOutlined,
} from '@ant-design/icons';
import { useTranslation } from 'react-i18next';
import { useAccess } from '@/auth/access';
import { useStyles } from './AppSidebar.styles';

const { Sider } = Layout;

export type AppSidebarProps = {
  collapsed: boolean;
};

export function AppSidebar({ collapsed }: AppSidebarProps) {
  const { t } = useTranslation();
  const { styles, cx } = useStyles();
  const { location } = useRouterState();
  const navigate = useNavigate();
  const selectedKey = resolveSelectedKey(location.pathname);

  // The only page nobody but an Owner can read.
  const isOwner = useAccess().can('administer');

  const items = useMemo(
    () => [
      { type: 'group' as const, label: t('nav.groupPlanning'), key: 'g-planning' },
      {
        key: 'home',
        icon: <PieChartOutlined />,
        label: <Link to="/">{t('nav.dashboard')}</Link>,
      },
      {
        key: 'people',
        icon: <TeamOutlined />,
        label: <Link to="/people">{t('nav.people')}</Link>,
      },
      {
        key: 'projects',
        icon: <FolderOutlined />,
        label: <Link to="/projects">{t('nav.projects')}</Link>,
      },
      { type: 'group' as const, label: t('nav.groupManagement'), key: 'g-management' },
      {
        key: 'roles-teams',
        icon: <IdcardOutlined />,
        label: <Link to="/roles-teams">{t('nav.rolesTeams')}</Link>,
      },
      { type: 'group' as const, label: t('nav.groupConfiguration'), key: 'g-config' },
      {
        key: 'time-config',
        icon: <ClockCircleOutlined />,
        label: <Link to="/time-config">{t('nav.timeConfig')}</Link>,
      },
      ...(isOwner
        ? [
            {
              key: 'users',
              icon: <UserOutlined />,
              label: <Link to="/users">{t('nav.users')}</Link>,
            },
          ]
        : []),
      {
        key: 'settings',
        icon: <SettingOutlined />,
        label: <Link to="/settings">{t('nav.settings')}</Link>,
      },
    ],
    [t, isOwner],
  );

  return (
    <Sider
      theme="light"
      width={220}
      collapsedWidth={80}
      collapsed={collapsed}
      trigger={null}
      className={styles.sider}
    >
      <div
        onClick={() => navigate({ to: '/' }).catch(() => undefined)}
        className={cx(styles.brand, collapsed && styles.brandCollapsed)}
      >
        <div className={styles.mark}>TS</div>
        {!collapsed && (
          <div className={styles.titleWrap}>
            <div className={styles.title}>TimeSloth</div>
            <div className={styles.subtitle}>Capacity planner</div>
          </div>
        )}
      </div>
      <Menu
        mode="inline"
        selectedKeys={[selectedKey]}
        inlineCollapsed={collapsed}
        className={styles.menu}
        items={items}
      />
    </Sider>
  );
}

function resolveSelectedKey(pathname: string): string {
  if (pathname.startsWith('/people')) return 'people';
  if (pathname.startsWith('/projects')) return 'projects';
  if (pathname.startsWith('/roles-teams')) return 'roles-teams';
  if (pathname.startsWith('/time-config')) return 'time-config';
  if (pathname.startsWith('/users')) return 'users';
  if (pathname.startsWith('/settings')) return 'settings';
  return 'home';
}
