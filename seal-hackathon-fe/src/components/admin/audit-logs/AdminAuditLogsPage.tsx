"use client";
import { useState, useEffect } from "react";
import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { Download, FileText, RotateCcw, Search, Shield } from "lucide-react";
import { App, Table, Tag, Input } from "antd";
import { apiRequest, fetchCurrentUser, type Paged } from "@/lib/api";
import { useDebounced } from "@/lib/useDebounced";

interface AuditLogItem {
  id: string;
  actorUserId: string | null;
  actorName: string | null;
  actorEmail: string | null;
  action: string;
  entityType: string | null;
  entityId: string | null;
  description: string;
  createdAt: string;
}

const PAGE_SIZE = 20;
const DAY_MS = 24 * 60 * 60 * 1000;

/** Start of the chosen period, or null for any time. */
function periodStart(period: string): string | null {
  if (period === "today") return new Date(new Date().setHours(0, 0, 0, 0)).toISOString();
  if (period === "7days") return new Date(Date.now() - 7 * DAY_MS).toISOString();
  if (period === "30days") return new Date(Date.now() - 30 * DAY_MS).toISOString();
  return null;
}

/** Spreadsheets run cells that start with these characters, and names come from users. */
function csvCell(value: string | null) {
  const text = value ?? "";
  return `"${(/^[=+\-@\t\r]/.test(text) ? `'${text}` : text).replaceAll("\"", "\"\"")}"`;
}

export default function AuditLogsPage() {
  const { message } = App.useApp();
  const [page, setPage] = useState(1);
  const [searchText, setSearchText] = useState("");
  const [actionFilter, setActionFilter] = useState("all");
  const [entityFilter, setEntityFilter] = useState("all");
  const [dateFilter, setDateFilter] = useState("all");
  const [from, setFrom] = useState<string | null>(null);
  const [exporting, setExporting] = useState(false);
  const search = useDebounced(searchText.trim());

  // Gate the page on the current user's Admin role; on error the user stays non-admin.
  const { data: currentUser, isLoading: authLoading } = useQuery({
    queryKey: ["current-user"],
    queryFn: fetchCurrentUser,
  });
  const isAdmin = currentUser?.roles.includes("Admin") ?? false;
  const authChecked = !authLoading;

  const logsUrl = (pageNumber: number, pageSize: number) => {
    const params = new URLSearchParams({ page: String(pageNumber), pageSize: String(pageSize) });
    if (search) params.set("search", search);
    if (actionFilter !== "all") params.set("action", actionFilter);
    if (entityFilter !== "all") params.set("entityType", entityFilter);
    if (from) params.set("from", from);
    return `/admin/audit-logs?${params}`;
  };

  const {
    data: logPage,
    isFetching: loading,
    error: logsError,
    refetch: loadLogs,
  } = useQuery({
    queryKey: ["audit-logs", logsUrl(page, PAGE_SIZE)],
    queryFn: () => apiRequest<Paged<AuditLogItem>>(logsUrl(page, PAGE_SIZE)),
    enabled: isAdmin,
    placeholderData: keepPreviousData,
  });
  const total = logPage?.total ?? 0;

  const { data: filterOptions } = useQuery({
    queryKey: ["audit-log-filters"],
    queryFn: () => apiRequest<{ actions: string[]; entityTypes: string[] }>("/admin/audit-logs/filters"),
    enabled: isAdmin,
  });

  useEffect(() => {
    if (logsError) message.error(logsError instanceof Error ? logsError.message : "Could not load audit logs.");
  }, [logsError, message]);

  const hasFilters = searchText.trim() || actionFilter !== "all" || entityFilter !== "all" || dateFilter !== "all";

  const clearFilters = () => {
    setSearchText("");
    setActionFilter("all");
    setEntityFilter("all");
    setDateFilter("all");
    setFrom(null);
    setPage(1);
  };

  /** Everything that matches the filters, not only the page on screen. */
  const fetchAllMatching = async () => {
    // Keyed by id: a row logged meanwhile pushes older ones onto the next page.
    const found = new Map<string, AuditLogItem>();
    for (let pageNumber = 1; ; pageNumber++) {
      const batch = await apiRequest<Paged<AuditLogItem>>(logsUrl(pageNumber, 200));
      batch.items.forEach((log) => found.set(log.id, log));
      if (batch.items.length < batch.pageSize) return [...found.values()];
    }
  };

  const exportCsv = async () => {
    setExporting(true);
    try {
      const headers = ["Time", "Actor", "Email", "Action", "Target Type", "Target Id", "Details"];
      const rows = (await fetchAllMatching()).map((log) => [
        new Date(log.createdAt).toLocaleString(),
        log.actorName ?? "System / Guest",
        log.actorEmail,
        log.action,
        log.entityType,
        log.entityId,
        log.description,
      ].map(csvCell).join(","));

      const blob = new Blob([[headers.join(","), ...rows].join("\n")], { type: "text/csv;charset=utf-8" });
      const url = URL.createObjectURL(blob);
      const link = document.createElement("a");
      link.href = url;
      link.download = `audit-logs-${new Date().toISOString().slice(0, 10)}.csv`;
      link.click();
      URL.revokeObjectURL(url);
    } catch (err) {
      message.error(err instanceof Error ? err.message : "Could not export audit logs.");
    } finally {
      setExporting(false);
    }
  };

  const columns = [
    {
      title: "Time",
      dataIndex: "createdAt",
      key: "createdAt",
      render: (t: string) => (
        <span style={{ fontSize: "0.85rem", color: "var(--color-text-2)" }}>
          {new Date(t).toLocaleString()}
        </span>
      ),
      width: "180px",
    },
    {
      title: "Actor",
      key: "actor",
      render: (_: unknown, record: AuditLogItem) => (
        <div>
          <div style={{ fontWeight: 600, fontSize: "0.9rem" }}>{record.actorName || "System / Guest"}</div>
          {record.actorEmail && (
            <div style={{ fontSize: "0.75rem", color: "var(--color-text-3)" }}>{record.actorEmail}</div>
          )}
        </div>
      ),
      width: "200px",
    },
    {
      title: "Action",
      dataIndex: "action",
      key: "action",
      render: (action: string) => {
        let color = "blue";
        if (action.includes("delete")) color = "volcano";
        else if (action.includes("create")) color = "green";
        else if (action.includes("update") || action.includes("edit")) color = "orange";
        else if (action.includes("login") || action.includes("auth")) color = "purple";
        return <Tag color={color}>{action}</Tag>;
      },
      width: "150px",
    },
    {
      title: "Target Type",
      dataIndex: "entityType",
      key: "entityType",
      render: (type: string | null) => (
        type ? <span className="badge badge-neutral">{type}</span> : "-"
      ),
      width: "120px",
    },
    {
      title: "Details",
      dataIndex: "description",
      key: "description",
      render: (desc: string) => (
        <span style={{ fontSize: "0.88rem", color: "var(--color-text-1)" }}>{desc}</span>
      ),
    },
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
      <div className="page-header" style={{ display: "flex", justifyContent: "space-between", alignItems: "center", flexWrap: "wrap", gap: "1rem" }}>
        <div>
          <h1 className="page-title" style={{ display: "flex", alignItems: "center", gap: "0.5rem" }}>
            <FileText size={28} /> System Audit Logs
          </h1>
        </div>
        <div style={{ display: "flex", gap: "0.75rem", alignItems: "center" }}>
          <button className="btn btn-secondary btn-icon" onClick={() => loadLogs()} disabled={loading} title="Refresh logs">
            <RotateCcw size={15} />
          </button>
          <button className="btn btn-secondary" onClick={exportCsv} disabled={total === 0 || exporting}>
            <Download size={15} /> {exporting ? "Exporting…" : "Export CSV"}
          </button>
        </div>
      </div>

      <div className="glass-card" style={{ display: "flex", gap: "0.75rem", flexWrap: "wrap", alignItems: "center", marginBottom: "1rem" }}>
        <Input
          prefix={<Search size={16} style={{ color: "var(--color-text-3)" }} />}
          placeholder="Search action, actor, details..."
          value={searchText}
          maxLength={100}
          onChange={(e) => { setSearchText(e.target.value); setPage(1); }}
          style={{ flex: "1 1 260px" }}
          allowClear
        />
        <select className="form-input" value={actionFilter} onChange={(event) => { setActionFilter(event.target.value); setPage(1); }} style={{ flex: "0 1 190px" }}>
          <option value="all">All actions</option>
          {filterOptions?.actions.map((action) => <option key={action} value={action}>{action}</option>)}
        </select>
        <select className="form-input" value={entityFilter} onChange={(event) => { setEntityFilter(event.target.value); setPage(1); }} style={{ flex: "0 1 170px" }}>
          <option value="all">All targets</option>
          {filterOptions?.entityTypes.map((entity) => <option key={entity} value={entity}>{entity}</option>)}
        </select>
        <select
          className="form-input"
          value={dateFilter}
          onChange={(event) => {
            setDateFilter(event.target.value);
            setFrom(periodStart(event.target.value));
            setPage(1);
          }}
          style={{ flex: "0 1 150px" }}
        >
          <option value="all">Any time</option>
          <option value="today">Today</option>
          <option value="7days">Last 7 days</option>
          <option value="30days">Last 30 days</option>
        </select>
        {hasFilters && (
          <button className="btn btn-ghost btn-sm" onClick={clearFilters}>
            Clear filters
          </button>
        )}
        <span className="badge badge-neutral">{total} logs</span>
      </div>

      <div className="card">
        <Table
          className="custom-antd-table"
          dataSource={logPage?.items ?? []}
          columns={columns}
          rowKey="id"
          loading={loading}
          pagination={{ current: page, pageSize: PAGE_SIZE, total, showSizeChanger: false, onChange: setPage }}
        />
      </div>
    </div>
  );
}
