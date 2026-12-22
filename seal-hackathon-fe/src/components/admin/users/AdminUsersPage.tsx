"use client";
import { useState, useEffect } from "react";
import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { Users, UserPlus, CheckCircle, XCircle, Mail, Shield, Building2 } from "lucide-react";
import { App, Table, Tag, Button, Modal, Form, Input, Select } from "antd";
import { apiRequest, fetchCurrentUser, type Paged } from "@/lib/api";
import { useDebounced } from "@/lib/useDebounced";

interface UserItem {
  id: string;
  name: string;
  email: string;
  type: string;
  role: string;
  status: string;
  uni: string;
  /** Only meaningful for judges; drives the RQ3 faculty-vs-guest comparison. */
  judgeType: JudgeType;
}

type JudgeType = "Unspecified" | "Internal" | "Guest";

const JUDGE_TYPE_OPTIONS: { value: JudgeType; label: string }[] = [
  { value: "Unspecified", label: "Unlabelled" },
  { value: "Internal", label: "Faculty" },
  { value: "Guest", label: "Guest" },
];

const TABS = [
  { key: "approved", label: "Approved Users" },
  { key: "pending", label: "Pending Users" },
  { key: "requests", label: "Role Requests" },
] as const;

interface RoleRequestItem {
  id: string;
  name: string;
  email: string;
  currentRole: string;
  requestedRole: string;
  uni: string;
}

interface BackendUser {
  id: string;
  fullName: string;
  email: string;
  studentType?: string | null;
  roles?: string[];
  isApproved: boolean;
  schoolName?: string | null;
  judgeType?: JudgeType;
}

interface CreatedJudge {
  email: string;
  password: string;
  fullName?: string;
  company?: string;
}

interface CreateJudgeValues {
  name: string;
  email: string;
  company?: string;
}

export default function UsersPage() {
  const { message, modal } = App.useApp();
  const [activeTab, setActiveTab] = useState<"approved" | "pending" | "requests">("approved");
  const [page, setPage] = useState(1);
  const [searchText, setSearchText] = useState("");
  const search = useDebounced(searchText.trim());
  const [isModalOpen, setIsModalOpen] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  // Per-row action guard (`approve-<id>` / `reject-<id>`) against double-clicks.
  const [busyAction, setBusyAction] = useState<string | null>(null);
  const [createdJudge, setCreatedJudge] = useState<CreatedJudge | null>(null);

  const { data: currentUser, isLoading: authLoading } = useQuery({
    queryKey: ["current-user"],
    queryFn: fetchCurrentUser,
  });
  const isAdmin = currentUser?.roles.includes("Admin") ?? false;
  const authChecked = !authLoading;

  const {
    data: userPage,
    isFetching: usersFetching,
    error: usersError,
    refetch: loadUsers,
  } = useQuery({
    queryKey: ["admin-users", activeTab, search, page],
    queryFn: async () => {
      const params = new URLSearchParams({ approved: String(activeTab === "approved"), page: String(page) });
      if (search) params.set("search", search);
      const data = await apiRequest<Paged<BackendUser>>(`/admin/users?${params}`);
      const items = data.items.map<UserItem>((user) => {
        const mappedRole = user.roles?.includes("Admin") ? "Admin"
            : user.roles?.includes("Mentor") ? "Mentor"
            : user.roles?.includes("Judge") ? "Judge"
            : "Member";
        return {
          id: user.id,
          name: user.fullName,
          email: user.email,
          type: user.studentType ?? user.roles?.join(", ") ?? "Member",
          role: mappedRole,
          status: user.isApproved ? "Approved" : "Pending",
          uni: user.schoolName ?? "-",
          judgeType: user.judgeType ?? "Unspecified",
        };
      });
      return { ...data, items };
    },
    enabled: isAdmin && activeTab !== "requests",
    placeholderData: keepPreviousData,
  });

  const {
    data: roleRequests = [],
    isFetching: roleRequestsFetching,
    error: roleRequestsError,
    refetch: loadRoleRequests,
  } = useQuery({
    queryKey: ["admin-role-requests"],
    queryFn: async () => {
      const data = await apiRequest<{ id: string; fullName: string; email: string; roles?: string[]; requestedRole?: string; schoolName?: string | null }[]>("/admin/users/role-requests");
      return data.map<RoleRequestItem>((user) => {
        const currentRole = user.roles?.includes("Admin") ? "Admin"
            : user.roles?.includes("Mentor") ? "Mentor"
            : user.roles?.includes("Judge") ? "Judge"
            : "Member";
        return {
          id: user.id,
          name: user.fullName,
          email: user.email,
          currentRole,
          requestedRole: user.requestedRole ?? "",
          uni: user.schoolName ?? "-",
        };
      });
    },
    enabled: isAdmin,
  });

  // Approving or rejecting the last person on a page leaves that page empty.
  if (page > 1 && !usersFetching && userPage?.items.length === 0) setPage(page - 1);

  const loading = usersFetching || roleRequestsFetching;

  useEffect(() => {
    if (usersError) message.error(usersError instanceof Error ? usersError.message : "Could not load users.");
  }, [usersError, message]);
  useEffect(() => {
    if (roleRequestsError) message.error(roleRequestsError instanceof Error ? roleRequestsError.message : "Could not load role requests.");
  }, [roleRequestsError, message]);

  const handleRoleRequest = async (userId: string, approve: boolean, requestedRole: string) => {
    const actionKey = `${approve ? "approve" : "reject"}-role-${userId}`;
    if (busyAction) return;
    setBusyAction(actionKey);
    try {
      await apiRequest(`/admin/users/${userId}/role-request/handle?approve=${approve}`, {
        method: "PUT",
      });
      message.success(`Successfully ${approve ? "approved" : "declined"} request for ${requestedRole} role.`);
      await loadRoleRequests();
      await loadUsers();
    } catch (err) {
      message.error(err instanceof Error ? err.message : `Could not process role request.`);
    } finally {
      setBusyAction(null);
    }
  };

  const handleUpdateRole = async (userId: string, newRole: string) => {
    setBusyAction(`role-${userId}`);
    try {
      await apiRequest(`/admin/users/${userId}/role`, {
        method: "PUT",
        body: JSON.stringify({ role: newRole }),
      });
      message.success("User role updated successfully.");
      await loadUsers();
    } catch (err) {
      message.error(err instanceof Error ? err.message : "Could not update user role.");
    } finally {
      setBusyAction(null);
    }
  };

  const handleApprove = async (id: string) => {
    if (busyAction) return;
    setBusyAction(`approve-${id}`);
    try {
      await apiRequest(`/admin/users/${id}/approve`, { method: "PUT" });
      message.success("User approved successfully");
      await loadUsers();
    } catch (err) {
      message.error(err instanceof Error ? err.message : "Could not approve user.");
    } finally {
      setBusyAction(null);
    }
  };

  // Judges created through the guest flow are labelled automatically; this covers
  // accounts that predate the field and the occasional miscategorised one.
  const handleJudgeTypeChange = async (record: UserItem, judgeType: JudgeType) => {
    try {
      await apiRequest(`/admin/users/${record.id}/judge-type`, {
        method: "PUT",
        body: JSON.stringify({ judgeType }),
      });
      message.success(`Judge type updated for ${record.name}.`);
      await loadUsers();
    } catch (err) {
      message.error(err instanceof Error ? err.message : "Could not update judge type.");
    }
  };

  const handleReject = (record: UserItem) => {
    modal.confirm({
      title: `Reject ${record.name}?`,
      content: "The user will be denied access to the platform.",
      okText: "Reject",
      okButtonProps: { danger: true },
      onOk: async () => {
        setBusyAction(`reject-${record.id}`);
        try {
          await apiRequest(`/admin/users/${record.id}/reject`, { method: "PUT" });
          message.success("User rejected successfully");
          await loadUsers();
        } catch (err) {
          message.error(err instanceof Error ? err.message : "Could not reject user.");
        } finally {
          setBusyAction(null);
        }
      },
    });
  };

  const handleCreateJudge = async (values: CreateJudgeValues) => {
    setSubmitting(true);
    try {
      const res = await apiRequest<CreatedJudge>("/admin/users/create-judge", {
        method: "POST",
        body: JSON.stringify({
          name: values.name,
          email: values.email,
          company: values.company
        })
      });
      setCreatedJudge(res);
      message.success("Guest judge account generated successfully!");
      await loadUsers();
    } catch (err) {
      message.error(err instanceof Error ? err.message : "Could not create guest judge.");
    } finally {
      setSubmitting(false);
    }
  };

  const columns = [
    { title: 'Name', dataIndex: 'name', key: 'name', render: (t: string) => <b>{t}</b> },
    { title: 'Email', dataIndex: 'email', key: 'email' },
    { title: 'Type', dataIndex: 'type', key: 'type', render: (t: string) => (
      <Tag color={t.includes("FPT") ? "orange" : "blue"}>{t}</Tag>
    )},
    { title: 'University', dataIndex: 'uni', key: 'uni' },
    {
      title: 'Judge type',
      key: 'judgeType',
      render: (_: unknown, record: UserItem) =>
        record.role !== "Judge" ? (
          <span className="text-muted">—</span>
        ) : (
          <Select<JudgeType>
            size="small"
            style={{ width: 130 }}
            value={record.judgeType}
            options={JUDGE_TYPE_OPTIONS}
            onChange={(value) => handleJudgeTypeChange(record, value)}
            aria-label={`Judge type for ${record.name}`}
          />
        ),
    },
    { title: 'Status', dataIndex: 'status', key: 'status', render: (t: string) => (
      <Tag color={t === "Pending" ? "warning" : "success"}>{t}</Tag>
    )},
    {
      title: 'Action', key: 'action', render: (_: unknown, record: UserItem) => (
        record.status === "Pending" ? (
          <div style={{ display: 'flex', gap: '8px' }}>
            <Button
              size="small"
              type="primary"
              loading={busyAction === `approve-${record.id}`}
              disabled={busyAction !== null && busyAction !== `approve-${record.id}`}
              onClick={() => handleApprove(record.id)}
              icon={<CheckCircle size={14} />}
            >
              Approve
            </Button>
            <Button
              size="small"
              danger
              loading={busyAction === `reject-${record.id}`}
              disabled={busyAction !== null && busyAction !== `reject-${record.id}`}
              onClick={() => handleReject(record)}
              icon={<XCircle size={14} />}
            >
              Reject
            </Button>
          </div>
        ) : (
          <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
            <span style={{ fontSize: "0.85rem", color: "var(--color-text-3)" }}>Role:</span>
            <Select
              size="small"
              value={record.role}
              style={{ width: 110 }}
              onChange={(value) => handleUpdateRole(record.id, value)}
              disabled={busyAction !== null}
              loading={busyAction === `role-${record.id}`}
              options={[
                { value: "Member", label: "Member" },
                { value: "Mentor", label: "Mentor" },
                { value: "Judge", label: "Judge" },
                { value: "Admin", label: "Admin" },
              ]}
            />
          </div>
        )
      )
    }
  ];

  const roleRequestColumns = [
    { title: 'Name', dataIndex: 'name', key: 'name', render: (t: string) => <b>{t}</b> },
    { title: 'Email', dataIndex: 'email', key: 'email' },
    { title: 'Current Role', dataIndex: 'currentRole', key: 'currentRole', render: (t: string) => <Tag color="blue">{t}</Tag> },
    { title: 'Requested Role', dataIndex: 'requestedRole', key: 'requestedRole', render: (t: string) => <Tag color="purple">{t}</Tag> },
    { title: 'University', dataIndex: 'uni', key: 'uni' },
    {
      title: 'Action', key: 'action', render: (_: unknown, record: RoleRequestItem) => (
        <div style={{ display: 'flex', gap: '8px' }}>
          <Button
            size="small"
            type="primary"
            loading={busyAction === `approve-role-${record.id}`}
            disabled={busyAction !== null && busyAction !== `approve-role-${record.id}`}
            onClick={() => handleRoleRequest(record.id, true, record.requestedRole)}
            icon={<CheckCircle size={14} />}
          >
            Approve
          </Button>
          <Button
            size="small"
            danger
            loading={busyAction === `reject-role-${record.id}`}
            disabled={busyAction !== null && busyAction !== `reject-role-${record.id}`}
            onClick={() => handleRoleRequest(record.id, false, record.requestedRole)}
            icon={<XCircle size={14} />}
          >
            Reject
          </Button>
        </div>
      )
    }
  ];

  if (!authChecked) {
    return (
      <div className="empty-state">
        <span className="spinner" />
        <div className="empty-title">Checking access</div>
      </div>
    );
  }

  if (!isAdmin) {
    return (
      <div style={{ padding: 40, textAlign: "center" }}>
        <Shield size={48} style={{ color: "var(--color-danger)", marginBottom: 16 }} />
        <h2>Access Denied</h2>
        <p>This page is restricted to Event Administrators only.</p>
      </div>
    );
  }

  return (
    <div>
      <div className="page-header" style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
        <div>
          <h1 className="page-title"><Users size={28} /> User Management</h1>
        </div>
        <button className="btn btn-primary" onClick={() => setIsModalOpen(true)}>
          <UserPlus size={16} /> Create Guest Judge
        </button>
      </div>

      <div style={{ display: "flex", flexWrap: "wrap", gap: "1rem", marginBottom: "1.5rem" }}>
        {TABS.map((tab) => (
          <button
            key={tab.key}
            className={`btn ${activeTab === tab.key ? "btn-primary" : "btn-secondary"}`}
            onClick={() => { setActiveTab(tab.key); setPage(1); }}
          >
            {tab.label}
          </button>
        ))}
        {activeTab !== "requests" && (
          <Input
            allowClear
            placeholder="Search name, email or student code"
            aria-label="Search users"
            value={searchText}
            maxLength={100}
            onChange={(event) => { setSearchText(event.target.value); setPage(1); }}
            style={{ maxWidth: 320 }}
          />
        )}
      </div>

      <div className="card">
        {activeTab === "requests" ? (
          <Table 
            className="custom-antd-table"
            dataSource={roleRequests} 
            columns={roleRequestColumns} 
            rowKey="id" 
            loading={loading}
            pagination={false}
          />
        ) : (
          <Table 
            className="custom-antd-table"
            dataSource={userPage?.items ?? []}
            columns={columns} 
            rowKey="id" 
            loading={loading}
            pagination={{
              current: page,
              pageSize: userPage?.pageSize ?? 20,
              total: userPage?.total ?? 0,
              showSizeChanger: false,
              hideOnSinglePage: true,
              onChange: setPage,
            }}
          />
        )}
      </div>

      <Modal 
        title={<><Shield size={18} style={{ marginRight: 8, verticalAlign: 'middle', display: 'inline' }} /> Create Guest Judge Account</>}
        open={isModalOpen} 
        onCancel={() => { setIsModalOpen(false); setCreatedJudge(null); }}
        footer={null}
      >
        {createdJudge ? (
          <div style={{ padding: "10px 0" }}>
            <div style={{ background: "rgba(16,185,129,0.1)", border: "1px solid rgba(16,185,129,0.2)", padding: "1rem", borderRadius: "8px", marginBottom: "1rem" }}>
              <strong style={{ color: "var(--color-emerald)", display: "block", marginBottom: "0.5rem" }}>Account Generated Successfully!</strong>
              <p style={{ fontSize: "0.85rem", color: "var(--color-text-2)", margin: 0 }}>
                Please copy the temporary credentials below. The password will only be shown once.
              </p>
            </div>

            <div className="form-group" style={{ marginBottom: "1rem" }}>
              <label className="form-label">Email Address</label>
              <Input.Search
                value={createdJudge.email}
                enterButton="Copy"
                onSearch={() => {
                  navigator.clipboard.writeText(createdJudge.email);
                  message.success("Email copied!");
                }}
              />
            </div>

            <div className="form-group">
              <label className="form-label">Temporary Password</label>
              <Input.Search
                value={createdJudge.password}
                enterButton="Copy"
                onSearch={() => {
                  navigator.clipboard.writeText(createdJudge.password);
                  message.success("Password copied!");
                }}
              />
            </div>

            <Button type="primary" block style={{ marginTop: "1.5rem" }} onClick={() => { setIsModalOpen(false); setCreatedJudge(null); }}>
              Done
            </Button>
          </div>
        ) : (
          <Form layout="vertical" onFinish={handleCreateJudge} style={{ marginTop: 20 }}>
            <Form.Item name="name" label="Judge Name" rules={[{ required: true }]}>
              <Input prefix={<Users size={16} />} placeholder="Dr. John Doe" />
            </Form.Item>
            <Form.Item name="email" label="Email Address" rules={[{ required: true, type: 'email' }]}>
              <Input prefix={<Mail size={16} />} placeholder="judge@example.com" />
            </Form.Item>
            <Form.Item name="company" label="Company / University" rules={[{ required: true }]}>
              <Input prefix={<Building2 size={16} />} placeholder="Tech Corp / FPT" />
            </Form.Item>
            <div style={{ color: "var(--color-text-3)", fontSize: "0.85rem", marginBottom: 20 }}>
              * Temporary credentials will be generated securely. You will need to copy and share them with the guest judge.
            </div>
            <Button type="primary" htmlType="submit" loading={submitting} block>Generate Account</Button>
          </Form>
        )}
      </Modal>
    </div>
  );
}
