/* Generated from JSX via Babel (preset: react); this file is the source of record. */
/*  Shared "not yet available" banner  */

const NotAvailableBanner = ({
  title,
  body
}) => /*#__PURE__*/React.createElement("div", {
  style: {
    display: "flex",
    gap: 14,
    alignItems: "flex-start",
    padding: "14px 18px",
    borderRadius: 10,
    background: "var(--surface)",
    border: "1px solid var(--line)",
    marginBottom: 16
  }
}, /*#__PURE__*/React.createElement("div", {
  style: {
    width: 32,
    height: 32,
    borderRadius: 8,
    flexShrink: 0,
    background: "var(--surface-2)",
    color: "var(--text-mute)",
    display: "grid",
    placeItems: "center"
  }
}, /*#__PURE__*/React.createElement(Icon, {
  name: "info",
  size: 15
})), /*#__PURE__*/React.createElement("div", null, /*#__PURE__*/React.createElement("div", {
  style: {
    fontWeight: 600,
    fontSize: 13.5,
    marginBottom: 3
  }
}, title), /*#__PURE__*/React.createElement("div", {
  style: {
    fontSize: 12.5,
    color: "var(--text-mute)",
    lineHeight: 1.5
  }
}, body)));

/*  Users  */

const AdminUsersPage = () => {
  const t = useT();
  const [note, setNote] = React.useState(null);
  const [busy, setBusy] = React.useState(false);
  /* Counts created users: each one gives the form a new key, which empties it, and draws the list again. */
  const [created, setCreated] = React.useState(0);
  const [, setResets] = React.useState(0);
  /* From window, where the groups page puts the groups it has just changed. */
  const groups = window.GROUPS;
  /* Never simply the first group, which may be the one of administrators. */
  const usualGroup = groups.some(g => g.name === "default") ? "default" : "";
  const [group, setGroup] = React.useState(usualGroup);
  const submit = async e => {
    e.preventDefault();
    if (busy) return;
    const fields = Object.fromEntries(new FormData(e.target));
    const problem = newPasswordProblem(t, fields.password, fields.repeated);
    if (problem) {
      setNote({
        tone: "danger",
        text: problem
      });
      return;
    }
    setBusy(true);
    setNote(null);
    const res = await window.__hh_api("/api/admin/users", {
      method: "POST",
      body: JSON.stringify({
        username: fields.username,
        email: fields.email,
        password: fields.password,
        firstName: fields.firstName,
        middleName: fields.middleName,
        lastName: fields.lastName,
        group: group || null
      })
    }).catch(() => null);
    if (res && res.status === 401) {
      window.__hh_to_login();
      return;
    }
    const data = res ? await res.json().catch(() => ({})) : {};
    if (!res || !res.ok) {
      setBusy(false);
      setNote({
        tone: "danger",
        text: data.error || t("admin.users.create.failed")
      });
      return;
    }
    /* The user exists now, whether or not the list can be read again. */
    await window.__hh_load_data().catch(() => {});
    setBusy(false);
    setGroup(usualGroup);
    setCreated(n => n + 1);
    setNote({
      tone: "success",
      text: t("admin.users.created").replace("{username}", data.username)
    });
  };
  return /*#__PURE__*/React.createElement("div", {
    className: "page"
  }, /*#__PURE__*/React.createElement("div", {
    className: "page-head"
  }, /*#__PURE__*/React.createElement("div", null, /*#__PURE__*/React.createElement("h1", null, t("admin.users.title")), /*#__PURE__*/React.createElement("p", {
    className: "lede"
  }, t("admin.users.lede")))), /*#__PURE__*/React.createElement("div", {
    className: "grid dash"
  }, /*#__PURE__*/React.createElement("div", {
    className: "card flush"
  }, /*#__PURE__*/React.createElement("div", {
    className: "card-head"
  }, /*#__PURE__*/React.createElement("h3", null, t("admin.users.accounts")), /*#__PURE__*/React.createElement("button", {
    className: "btn sm"
  }, /*#__PURE__*/React.createElement(Icon, {
    name: "filter",
    size: 12
  }), t("common.filter"))), /*#__PURE__*/React.createElement("table", {
    className: "table"
  }, /*#__PURE__*/React.createElement("thead", null, /*#__PURE__*/React.createElement("tr", null, /*#__PURE__*/React.createElement("th", null, t("nav.users")), /*#__PURE__*/React.createElement("th", null, t("common.email")), /*#__PURE__*/React.createElement("th", null, t("common.group")), /*#__PURE__*/React.createElement("th", null, t("common.created")), /*#__PURE__*/React.createElement("th", null))), /*#__PURE__*/React.createElement("tbody", null, USERS.map(u => /*#__PURE__*/React.createElement("tr", {
    key: u.uuid
  }, /*#__PURE__*/React.createElement("td", null, /*#__PURE__*/React.createElement("div", {
    style: {
      display: "flex",
      gap: 10,
      alignItems: "center"
    }
  }, /*#__PURE__*/React.createElement(Avatar, {
    name: `${u.firstname} ${u.lastname}`
  }), /*#__PURE__*/React.createElement("div", {
    className: "stack"
  }, /*#__PURE__*/React.createElement("strong", {
    style: {
      fontWeight: 600
    }
  }, u.firstname, " ", u.lastname), /*#__PURE__*/React.createElement("span", {
    className: "sub mono"
  }, "@", u.username)))), /*#__PURE__*/React.createElement("td", null, u.email), /*#__PURE__*/React.createElement("td", {
    className: "pills"
  }, u.isAdmin ? /*#__PURE__*/React.createElement(Pill, {
    tone: "accent"
  }, "admin") : /*#__PURE__*/React.createElement(Pill, null, u.group || t("admin.users.create.nogroup")), u.twoFactor && /*#__PURE__*/React.createElement(Pill, {
    tone: "ok"
  }, "2FA")), /*#__PURE__*/React.createElement("td", {
    className: "mono"
  }, fmtAbs(u.createdAt)), /*#__PURE__*/React.createElement("td", {
    className: "actions"
  }, /*#__PURE__*/React.createElement(SetPasswordAction, {
    user: u
  }), /*#__PURE__*/React.createElement(UnlockAction, {
    user: u
  }), /*#__PURE__*/React.createElement(ResetTwoFactorAction, {
    user: u,
    onReset: () => setResets(n => n + 1)
  }), /*#__PURE__*/React.createElement("button", {
    className: "btn ghost sm"
  }, /*#__PURE__*/React.createElement(Icon, {
    name: "more",
    size: 14
  })), u.username !== "admin" && /*#__PURE__*/React.createElement("button", {
    className: "btn ghost sm danger"
  }, /*#__PURE__*/React.createElement(Icon, {
    name: "trash",
    size: 12
  })))))))), /*#__PURE__*/React.createElement("div", {
    className: "card"
  }, /*#__PURE__*/React.createElement("h3", {
    style: {
      marginTop: 0,
      fontSize: 14
    }
  }, t("admin.users.create")), /*#__PURE__*/React.createElement("p", {
    style: {
      color: "var(--text-mute)",
      fontSize: 12.5,
      marginTop: -6
    }
  }, t("admin.users.create.h")), /*#__PURE__*/React.createElement("form", {
    key: created,
    onSubmit: submit,
    style: {
      display: "flex",
      flexDirection: "column",
      gap: 12,
      marginTop: 12
    }
  }, note && /*#__PURE__*/React.createElement("div", {
    className: "note " + note.tone,
    role: note.tone === "danger" ? "alert" : "status"
  }, note.text), /*#__PURE__*/React.createElement("div", {
    className: "form-grid"
  }, /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", {
    htmlFor: "create-user-username"
  }, t("common.username")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    id: "create-user-username",
    name: "username",
    // Somebody else's account: nothing the browser knows about this one belongs here.
    autoComplete: "off",
    required: true,
    placeholder: "jnovak"
  })), /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", {
    htmlFor: "create-user-email"
  }, t("common.email")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    id: "create-user-email",
    name: "email",
    type: "email",
    autoComplete: "off",
    maxLength: 254,
    required: true,
    placeholder: "j@example.com"
  }))), /*#__PURE__*/React.createElement("div", {
    className: "form-grid"
  }, /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", {
    htmlFor: "create-user-password"
  }, t("common.password")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    id: "create-user-password",
    name: "password",
    type: "password",
    // Not "current-password": the browser would fill in the administrator's own.
    autoComplete: "new-password",
    required: true
  })), /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", {
    htmlFor: "create-user-repeated"
  }, t("acct.confirm_pw")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    id: "create-user-repeated",
    name: "repeated",
    type: "password",
    autoComplete: "new-password",
    required: true
  }))), /*#__PURE__*/React.createElement("div", {
    className: "form-grid cols-3"
  }, /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", null, t("common.first")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    name: "firstName",
    autoComplete: "off",
    maxLength: 100
  })), /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", null, t("common.middle")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    name: "middleName",
    autoComplete: "off",
    maxLength: 100
  })), /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", null, t("common.last")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    name: "lastName",
    autoComplete: "off",
    maxLength: 100
  }))), /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", {
    htmlFor: "create-user-group"
  }, t("common.group")), /*#__PURE__*/React.createElement("select", {
    className: "select",
    id: "create-user-group",
    value: group,
    onChange: e => setGroup(e.target.value)
  }, /*#__PURE__*/React.createElement("option", {
    value: ""
  }, t("admin.users.create.nogroup")), groups.map(g => /*#__PURE__*/React.createElement("option", {
    key: g.uuid,
    value: g.name
  }, g.name)))), group.toLowerCase() === "admin" && /*#__PURE__*/React.createElement("div", {
    // The server ignores the case of this name too when it decides who is an administrator.
    className: "note warn",
    role: "status"
  }, t("admin.users.create.admin")), /*#__PURE__*/React.createElement("button", {
    className: "btn primary",
    type: "submit",
    disabled: busy
  }, /*#__PURE__*/React.createElement(Icon, {
    name: "plus",
    size: 14
  }), t("btn.create"))))));
};

/* The button in a user's row and its dialog: gives the account a new password, which signs the
   user out everywhere. One's own is changed on the account page, which asks for the current one. */
const SetPasswordAction = ({
  user
}) => {
  const t = useT();
  const h = React.createElement;
  const [open, setOpen] = React.useState(false);
  const [password, setPassword] = React.useState("");
  const [repeated, setRepeated] = React.useState("");
  const [busy, setBusy] = React.useState(false);
  const [error, setError] = React.useState(null);
  const [done, setDone] = React.useState(false);
  const own = user.username === window.CURRENT_USER?.username;
  const show = () => {
    setPassword("");
    setRepeated("");
    setError(null);
    setDone(false);
    setOpen(true);
  };
  const close = () => setOpen(false);
  const submit = async e => {
    e.preventDefault();
    if (busy) return;
    const problem = newPasswordProblem(t, password, repeated);
    if (problem) {
      setError(problem);
      return;
    }
    setBusy(true);
    setError(null);
    const res = await window.__hh_api(`/api/admin/users/${encodeURIComponent(user.username)}/password`, {
      method: "PUT",
      body: JSON.stringify({
        newPassword: password
      })
    }).catch(() => null);
    const data = res ? await res.json().catch(() => ({})) : {};
    setBusy(false);
    if (!res || !res.ok) {
      setError(data.error || t("admin.users.setpw.failed"));
      return;
    }
    setPassword("");
    setRepeated("");
    setDone(true);
  };
  const field = (id, label, value, onChange, first) => h("div", {
    className: "field"
  }, h("label", {
    htmlFor: id
  }, label), h("input", {
    className: "input",
    id,
    type: "password",
    // Not "current-password": the browser would fill in the administrator's own.
    autoComplete: "new-password",
    autoFocus: first,
    required: true,
    value,
    onChange: e => onChange(e.target.value)
  }));
  return h(React.Fragment, null, h("button", {
    className: "btn ghost sm",
    disabled: own,
    title: t(own ? "admin.users.setpw.own" : "admin.users.setpw"),
    "aria-label": t("admin.users.setpw") + ": " + user.username,
    onClick: show
  }, h(Icon, {
    name: "key",
    size: 12
  })), h(Modal, {
    open,
    onClose: close,
    title: t("admin.users.setpw") + ": " + user.username,
    lede: t("admin.users.setpw.lede"),
    footer: h(React.Fragment, null, h("button", {
      className: "btn",
      type: "button",
      onClick: close
    }, t(done ? "btn.close" : "btn.cancel")), !done && h("button", {
      className: "btn primary",
      type: "submit",
      form: "hh-set-password-form",
      disabled: busy || !password || !repeated
    }, t("admin.users.setpw")))
  }, done ? h("div", {
    className: "note success",
    role: "status"
  }, t("admin.users.setpw.done")) : h("form", {
    id: "hh-set-password-form",
    onSubmit: submit,
    style: {
      display: "flex",
      flexDirection: "column",
      gap: 12
    }
  }, h("input", {
    // Tells password managers whose password this is.
    type: "text",
    autoComplete: "username",
    value: user.username,
    readOnly: true,
    hidden: true
  }), field("set-password-new", t("acct.new_pw"), password, setPassword, true), field("set-password-repeat", t("acct.confirm_pw"), repeated, setRepeated, false), error && h("div", {
    className: "note danger",
    role: "alert"
  }, error))));
};

/* The button in a user's row and its dialog: lifts every lock that failed sign-ins put on the
   username, whatever address or browser they came from. */
const UnlockAction = ({
  user
}) => {
  const t = useT();
  const h = React.createElement;
  const [open, setOpen] = React.useState(false);
  const [busy, setBusy] = React.useState(false);
  const [error, setError] = React.useState(null);
  const [done, setDone] = React.useState(false);
  const show = () => {
    setError(null);
    setDone(false);
    setOpen(true);
  };
  const close = () => setOpen(false);
  const unlock = async () => {
    if (busy) return;
    setBusy(true);
    setError(null);
    const res = await window.__hh_api(`/api/admin/users/${encodeURIComponent(user.username)}/unlock`, {
      method: "POST",
      body: "{}"
    }).catch(() => null);
    const data = res ? await res.json().catch(() => ({})) : {};
    setBusy(false);
    if (res && res.ok) setDone(true);else setError(data.error || t("admin.users.unlock.failed"));
  };
  return h(React.Fragment, null, h("button", {
    className: "btn ghost sm",
    title: t("admin.users.unlock"),
    "aria-label": t("admin.users.unlock") + ": " + user.username,
    onClick: show
  }, h(Icon, {
    name: "lock",
    size: 12
  })), h(Modal, {
    open,
    onClose: close,
    title: t("admin.users.unlock") + ": " + user.username,
    footer: h(React.Fragment, null, h("button", {
      className: "btn",
      type: "button",
      onClick: close
    }, t(done ? "btn.close" : "btn.cancel")), !done && h("button", {
      className: "btn primary",
      type: "button",
      disabled: busy,
      onClick: unlock
    }, t("admin.users.unlock")))
  }, done ? h("div", {
    className: "note success",
    role: "status"
  }, t("admin.users.unlock.done")) : h(React.Fragment, null, h("p", {
    style: {
      margin: 0,
      fontSize: 13
    }
  }, t("admin.users.unlock.h")), error && h("div", {
    className: "note danger",
    role: "alert",
    style: {
      marginTop: 12
    }
  }, error))));
};

/* The button in a user's row and its dialog: turns the two-factor authentication of somebody off who
   has lost the phone and the recovery codes, and signs them out everywhere. */
const ResetTwoFactorAction = ({
  user,
  onReset
}) => {
  const t = useT();
  const h = React.createElement;
  const [open, setOpen] = React.useState(false);
  const [busy, setBusy] = React.useState(false);
  const [error, setError] = React.useState(null);
  const [done, setDone] = React.useState(false);
  const own = user.username === window.CURRENT_USER?.username;
  const show = () => {
    setError(null);
    setDone(false);
    setOpen(true);
  };
  const close = () => setOpen(false);
  const reset = async () => {
    if (busy) return;
    setBusy(true);
    setError(null);
    const res = await window.__hh_api(`/api/admin/users/${encodeURIComponent(user.username)}/two-factor`, {
      method: "DELETE"
    }).catch(() => null);
    const data = res ? await res.json().catch(() => ({})) : {};
    setBusy(false);
    if (!res || !res.ok) {
      setError(data.error || t("admin.users.reset2fa.failed"));
      return;
    }
    user.twoFactor = false;
    setDone(true);
    onReset();
  };
  return h(React.Fragment, null, user.twoFactor && h("button", {
    className: "btn ghost sm",
    disabled: own,
    title: t(own ? "admin.users.reset2fa.own" : "admin.users.reset2fa"),
    "aria-label": t("admin.users.reset2fa") + ": " + user.username,
    onClick: show
  }, h(Icon, {
    name: "shield",
    size: 12
  })), h(Modal, {
    open,
    onClose: close,
    title: t("admin.users.reset2fa") + ": " + user.username,
    footer: h(React.Fragment, null, h("button", {
      className: "btn",
      type: "button",
      onClick: close
    }, t(done ? "btn.close" : "btn.cancel")), !done && h("button", {
      className: "btn danger",
      type: "button",
      disabled: busy,
      onClick: reset
    }, t("admin.users.reset2fa")))
  }, done ? h("div", {
    className: "note success",
    role: "status"
  }, t("admin.users.reset2fa.done")) : h(React.Fragment, null, h("p", {
    style: {
      margin: 0,
      fontSize: 13
    }
  }, t("admin.users.reset2fa.h")), error && h("div", {
    className: "note danger",
    role: "alert",
    style: {
      marginTop: 12
    }
  }, error))));
};

/*  Groups  */

const AdminGroupsPage = () => {
  const t = useT();
  const h = React.createElement;
  const [groups, setGroups] = React.useState(() => Array.isArray(window.GROUPS) ? window.GROUPS : []);
  const [note, setNote] = React.useState(null);
  const [busy, setBusy] = React.useState(false);

  const flash = (tone, text) => {
    setNote({
      tone,
      text
    });
    setTimeout(() => setNote(null), 3500);
  };

  /* Reload groups (+ members) from the backend and publish them globally. */
  const reload = React.useCallback(async () => {
    if (typeof window.__hh_loadGroups !== "function") return;
    const fresh = await window.__hh_loadGroups();
    window.GROUPS = fresh;
    setGroups(fresh);
  }, []);
  React.useEffect(() => {
    reload();
  }, [reload]);

  /* Runs an API mutation, then refreshes and flashes a success/error note. */
  const mutate = async (request, okText) => {
    if (busy) return;
    setBusy(true);
    try {
      const res = await request();
      if (res && res.ok) {
        await reload();
        flash("success", okText);
        return true;
      }
      const data = res ? await res.json().catch(() => ({})) : {};
      flash("danger", data.error || t("admin.groups.action_failed", "The action failed."));
      return false;
    } catch (err) {
      flash("danger", t("admin.groups.action_failed", "The action failed."));
      return false;
    } finally {
      setBusy(false);
    }
  };

  const createGroup = async e => {
    e.preventDefault();
    const form = e.target;
    const fd = new FormData(form);
    const name = (fd.get("name") || "").trim();
    const description = (fd.get("description") || "").trim();
    if (!name) return;
    const ok = await mutate(() => window.__hh_api("/api/admin/groups", {
      method: "POST",
      body: JSON.stringify({
        name,
        description
      })
    }), t("admin.groups.created", "Group created."));
    if (ok) form.reset();
  };

  const deleteGroup = name => {
    if (!window.confirm(t("admin.groups.delete_confirm", "Delete this group?"))) return;
    mutate(() => window.__hh_api(`/api/admin/groups/${encodeURIComponent(name)}`, {
      method: "DELETE"
    }), t("admin.groups.deleted", "Group deleted."));
  };

  const addMember = async (e, groupName) => {
    e.preventDefault();
    const form = e.target;
    const fd = new FormData(form);
    const username = (fd.get("username") || "").trim();
    const priority = parseInt(fd.get("priority"), 10) || 0;
    if (!username) return;
    const ok = await mutate(() => window.__hh_api(`/api/admin/groups/${encodeURIComponent(groupName)}/members`, {
      method: "POST",
      body: JSON.stringify({
        username,
        priority
      })
    }), t("admin.groups.member_added", "Member added."));
    if (ok) form.reset();
  };

  const removeMember = (groupName, username) => {
    mutate(() => window.__hh_api(`/api/admin/groups/${encodeURIComponent(groupName)}/members/${encodeURIComponent(username)}`, {
      method: "DELETE"
    }), t("admin.groups.member_removed", "Member removed."));
  };

  const sectionLabel = text => h("div", {
    style: {
      fontSize: 11.5,
      color: "var(--text-mute)",
      textTransform: "uppercase",
      letterSpacing: "0.06em",
      marginBottom: 8,
      fontWeight: 600
    }
  }, text);

  const groupCard = g => h("div", {
    className: "card",
    key: g.uuid || g.name
  }, h("div", {
    style: {
      display: "flex",
      justifyContent: "space-between",
      alignItems: "flex-start",
      marginBottom: 12
    }
  }, h("div", null, h("div", {
    style: {
      display: "flex",
      gap: 8,
      alignItems: "center",
      marginBottom: 4
    }
  }, h(Pill, {
    tone: g.name === "admin" ? "accent" : undefined
  }, g.name)), g.description ? h("div", {
    style: {
      color: "var(--text-dim)",
      fontSize: 12.5
    }
  }, g.description) : null), g.name !== "admin" ? h("button", {
    className: "btn ghost sm danger",
    disabled: busy,
    title: t("admin.groups.delete", "Delete group"),
    onClick: () => deleteGroup(g.name)
  }, h(Icon, {
    name: "trash",
    size: 12
  })) : null), h("div", {
    style: {
      borderTop: "1px solid var(--line)",
      paddingTop: 12,
      marginTop: 12
    }
  }, sectionLabel([t("common.members"), " \xB7 ", g.members.length]), g.members.length > 0 ? h("div", {
    style: {
      display: "flex",
      flexWrap: "wrap",
      gap: 6
    }
  }, g.members.map(m => h("div", {
    key: m.userId || m.username,
    style: {
      display: "flex",
      gap: 6,
      alignItems: "center",
      padding: "4px 4px 4px 10px",
      background: "var(--surface-2)",
      borderRadius: 999,
      fontSize: 12
    }
  }, h("span", null, m.username), h("span", {
    style: {
      color: "var(--text-mute)",
      fontSize: 11
    }
  }, t("common.priority").toLowerCase(), " ", m.priority), h("button", {
    className: "btn ghost sm danger",
    disabled: busy,
    title: t("admin.groups.remove_member", "Remove member"),
    onClick: () => removeMember(g.name, m.username),
    style: {
      padding: "2px 6px"
    }
  }, h(Icon, {
    name: "x",
    size: 11
  }))))) : h("span", {
    style: {
      fontSize: 12,
      color: "var(--text-mute)"
    }
  }, t("admin.groups.no_members"))), h("form", {
    onSubmit: e => addMember(e, g.name),
    style: {
      display: "flex",
      gap: 6,
      marginTop: 12,
      alignItems: "flex-end",
      flexWrap: "wrap"
    }
  }, h("div", {
    className: "field",
    style: {
      flex: 1,
      minWidth: 120
    }
  }, h("label", null, t("common.username")), h("input", {
    className: "input",
    name: "username",
    required: true,
    placeholder: "jnovak"
  })), h("div", {
    className: "field",
    style: {
      width: 88
    }
  }, h("label", null, t("common.priority")), h("input", {
    className: "input",
    name: "priority",
    type: "number",
    min: "0",
    max: "255",
    defaultValue: "0"
  })), h("button", {
    className: "btn sm",
    type: "submit",
    disabled: busy
  }, h(Icon, {
    name: "plus",
    size: 12
  }), t("admin.groups.add_member", "Add"))));

  return h("div", {
    className: "page"
  }, h("div", {
    className: "page-head"
  }, h("div", null, h("h1", null, t("admin.groups.title")), h("p", {
    className: "lede"
  }, t("admin.groups.lede")))), note ? h("div", {
    className: "note " + note.tone,
    style: {
      marginBottom: 14
    }
  }, note.text) : null, h("div", {
    className: "card",
    style: {
      marginBottom: 16
    }
  }, h("h3", {
    style: {
      marginTop: 0,
      fontSize: 14
    }
  }, t("admin.groups.new")), h("form", {
    onSubmit: createGroup,
    style: {
      display: "flex",
      gap: 10,
      marginTop: 12,
      alignItems: "flex-end",
      flexWrap: "wrap"
    }
  }, h("div", {
    className: "field",
    style: {
      flex: 1,
      minWidth: 160
    }
  }, h("label", null, t("common.name")), h("input", {
    className: "input",
    name: "name",
    maxLength: 64,
    required: true,
    placeholder: "developers"
  })), h("div", {
    className: "field",
    style: {
      flex: 2,
      minWidth: 200
    }
  }, h("label", null, t("common.description")), h("input", {
    className: "input",
    name: "description",
    maxLength: 500
  })), h("button", {
    className: "btn primary",
    type: "submit",
    disabled: busy
  }, h(Icon, {
    name: "plus",
    size: 14
  }), t("admin.groups.new")))), groups.length === 0 ? h(EmptyState, {
    title: t("admin.groups.empty", "No groups yet"),
    icon: "shield"
  }) : h("div", {
    className: "grid cols-3"
  }, groups.map(groupCard)));
};

/*  Permissions (tri-state, role-by-role)  */

const AdminPermissionsPage = () => {
  const t = useT();
  const rolesDesc = [...GROUPS].sort((a, b) => b.priority - a.priority);
  const [activeRole, setActiveRole] = React.useState(rolesDesc[0]?.uuid);
  const [grants, setGrants] = React.useState(() => JSON.parse(JSON.stringify(PERMISSION_GRANTS)));
  const setCell = (groupId, permKey, value) => {
    setGrants(prev => {
      const next = {
        ...prev,
        [groupId]: {
          ...(prev[groupId] || {})
        }
      };
      if (value == null) delete next[groupId][permKey];else next[groupId][permKey] = value;
      return next;
    });
  };
  const resolveEffective = (groupId, permKey) => {
    const start = GROUPS.find(g => g.uuid === groupId);
    if (!start) return {
      state: "deny",
      from: null
    };
    const chain = [...GROUPS].sort((a, b) => b.priority - a.priority).filter(g => g.priority <= start.priority);
    for (const g of chain) {
      const v = grants[g.uuid]?.[permKey];
      if (v) return {
        state: v,
        from: g.uuid === groupId ? null : g
      };
    }
    return {
      state: "deny",
      from: {
        name: t("perm.role.everyone")
      }
    };
  };
  return /*#__PURE__*/React.createElement("div", {
    className: "page"
  }, /*#__PURE__*/React.createElement("div", {
    className: "page-head"
  }, /*#__PURE__*/React.createElement("div", null, /*#__PURE__*/React.createElement("h1", null, t("admin.perms.title")), /*#__PURE__*/React.createElement("p", {
    className: "lede"
  }, t("perm.role.lede")))), PERMISSIONS.length === 0 ? /*#__PURE__*/React.createElement(React.Fragment, null, /*#__PURE__*/React.createElement(NotAvailableBanner, {
    title: "Permissions management not yet available",
    body: "The backend API for permission grants hasn't been implemented yet. This section will let you configure per-group allow/deny rules for every panel action."
  }), /*#__PURE__*/React.createElement("div", {
    className: "coming-soon"
  }, /*#__PURE__*/React.createElement("div", {
    className: "ico"
  }, /*#__PURE__*/React.createElement(Icon, {
    name: "lock",
    size: 16
  })), /*#__PURE__*/React.createElement("div", null, /*#__PURE__*/React.createElement("strong", null, "Coming soon"), /*#__PURE__*/React.createElement("p", null, "Fine-grained permissions with tri-state allow / inherit / deny per group will be available once the backend support is added.")))) : /*#__PURE__*/React.createElement(React.Fragment, null, /*#__PURE__*/React.createElement("div", {
    className: "role-tabs",
    role: "tablist"
  }, rolesDesc.map(g => /*#__PURE__*/React.createElement("button", {
    key: g.uuid,
    className: activeRole === g.uuid ? "on" : "",
    onClick: () => setActiveRole(g.uuid)
  }, /*#__PURE__*/React.createElement(Icon, {
    name: "shield",
    size: 13
  }), g.name, /*#__PURE__*/React.createElement("span", {
    className: "pri"
  }, "pri ", g.priority)))), /*#__PURE__*/React.createElement("div", {
    className: "card flush"
  }, /*#__PURE__*/React.createElement("table", {
    className: "perm-matrix"
  }, /*#__PURE__*/React.createElement("thead", null, /*#__PURE__*/React.createElement("tr", null, /*#__PURE__*/React.createElement("th", null, t("perm.col.perm")), /*#__PURE__*/React.createElement("th", {
    style: {
      width: 100
    }
  }, t("perm.col.scope")), /*#__PURE__*/React.createElement("th", {
    style: {
      width: 80
    }
  }, t("perm.col.risk")), /*#__PURE__*/React.createElement("th", {
    style: {
      width: 280
    }
  }, t("perm.col.state")), /*#__PURE__*/React.createElement("th", {
    style: {
      width: 220
    }
  }, t("perm.col.eff")))), /*#__PURE__*/React.createElement("tbody", null, PERMISSIONS.map(p => {
    const explicit = grants[activeRole]?.[p.key];
    const eff = resolveEffective(activeRole, p.key);
    return /*#__PURE__*/React.createElement("tr", {
      key: p.key
    }, /*#__PURE__*/React.createElement("td", null, /*#__PURE__*/React.createElement("div", {
      className: "perm-name"
    }, t("perm.label." + p.key)), /*#__PURE__*/React.createElement("div", {
      className: "perm-key"
    }, p.key)), /*#__PURE__*/React.createElement("td", null, /*#__PURE__*/React.createElement(Pill, null, p.scope)), /*#__PURE__*/React.createElement("td", null, /*#__PURE__*/React.createElement("span", {
      className: "perm-risk-" + p.risk
    }, p.risk)), /*#__PURE__*/React.createElement("td", null, /*#__PURE__*/React.createElement("div", {
      className: "tri-seg",
      role: "radiogroup"
    }, /*#__PURE__*/React.createElement("button", {
      className: explicit === "allow" ? "on allow" : "",
      onClick: () => setCell(activeRole, p.key, "allow")
    }, /*#__PURE__*/React.createElement(Icon, {
      name: "check",
      size: 11
    }), t("perm.state.allow")), /*#__PURE__*/React.createElement("button", {
      className: explicit == null ? "on inherit" : "",
      onClick: () => setCell(activeRole, p.key, null)
    }, t("perm.state.inherit")), /*#__PURE__*/React.createElement("button", {
      className: explicit === "deny" ? "on deny" : "",
      onClick: () => setCell(activeRole, p.key, "deny")
    }, /*#__PURE__*/React.createElement(Icon, {
      name: "x",
      size: 11
    }), t("perm.state.deny")))), /*#__PURE__*/React.createElement("td", null, /*#__PURE__*/React.createElement("div", {
      className: "tri-eff"
    }, /*#__PURE__*/React.createElement("span", {
      className: "pill-eff " + eff.state
    }, t("perm.state." + eff.state)), eff.from && /*#__PURE__*/React.createElement("span", {
      style: {
        marginLeft: 6
      }
    }, t("perm.inherit_from"), " ", /*#__PURE__*/React.createElement("strong", {
      style: {
        color: "var(--text-dim)"
      }
    }, eff.from.name)))));
  })))), /*#__PURE__*/React.createElement("div", {
    className: "note",
    style: {
      marginTop: 14
    }
  }, t("perm.explain"))));
};

/*  Audit log  */

/* Audit log: the panel's security events, newest first, read from /api/admin/audit a page at a
   time. Everything shown is whatever the server holds — user agents, request paths and typed
   usernames come from clients as they were — so it is only ever rendered as text. */
const AUDIT_CATEGORIES = {
  all: null,
  auth: ["User.Login.Success", "User.Login.Failed", "User.Login.Blocked", "User.Logout", "User.PasswordChanged", "User.AddressRemembered", "User.Login.RateLimited", "User.TwoFactor.Enabled", "User.TwoFactor.Disabled", "User.TwoFactor.RecoveryCodesRenewed", "User.TwoFactor.RecoveryCodeUsed", "User.TwoFactor.CodeFailed"],
  security: ["Security.AccountLockout", "Security.RateLimited", "Security.UnauthorizedAccessAttempt", "Security.HttpsRequired", "Security.EventsSuppressed", "Session.Revoked"],
  admin: ["User.Created", "User.Deleted", "User.Unlocked", "User.PasswordSet", "User.TwoFactor.Reset", "User.StaySignedInChanged", "Group.StaySignedInChanged", "Security.LockoutSettingsUpdated", "Security.AuditRetentionUpdated", "Security.SessionSettingsUpdated", "Security.PasswordSettingsUpdated", "Security.TwoFactorSettingsUpdated", "Daemon.AuthorityAdded", "Daemon.AuthorityRemoved", "Node.Created", "Node.Updated", "Node.Deleted", "Node.Paired", "Node.KeyTrusted"],
  system: ["Setup.Started", "Setup.CodeRejected", "Setup.Completed", "Audit.Pruned"]
};
const AUDIT_DECORATION = {
  "User.Login.Success": { ico: "log_in", tone: "ok" },
  "User.Login.Failed": { ico: "lock", tone: "danger" },
  "User.Login.Blocked": { ico: "lock", tone: "danger" },
  "User.Login.RateLimited": { ico: "clock", tone: "warn" },
  "User.Logout": { ico: "log_out", tone: "default" },
  "User.Created": { ico: "user", tone: "ok" },
  "User.Deleted": { ico: "trash", tone: "danger" },
  "User.Unlocked": { ico: "check", tone: "ok" },
  "User.PasswordChanged": { ico: "key", tone: "ok" },
  "User.AddressRemembered": { ico: "globe", tone: "default" },
  "User.PasswordSet": { ico: "key", tone: "warn" },
  "User.TwoFactor.Enabled": { ico: "shield", tone: "ok" },
  "User.TwoFactor.Disabled": { ico: "shield", tone: "warn" },
  "User.TwoFactor.Reset": { ico: "shield", tone: "warn" },
  "User.TwoFactor.RecoveryCodesRenewed": { ico: "key", tone: "ok" },
  "User.TwoFactor.RecoveryCodeUsed": { ico: "key", tone: "warn" },
  "User.TwoFactor.CodeFailed": { ico: "alert", tone: "danger" },
  "User.StaySignedInChanged": { ico: "key", tone: "default" },
  "Group.StaySignedInChanged": { ico: "users", tone: "default" },
  "Security.AccountLockout": { ico: "lock", tone: "danger" },
  "Security.RateLimited": { ico: "clock", tone: "warn" },
  "Security.UnauthorizedAccessAttempt": { ico: "shield", tone: "danger" },
  "Security.HttpsRequired": { ico: "shield", tone: "warn" },
  "Security.EventsSuppressed": { ico: "filter", tone: "warn" },
  "Session.Revoked": { ico: "log_out", tone: "warn" },
  "Security.LockoutSettingsUpdated": { ico: "settings", tone: "default" },
  "Security.AuditRetentionUpdated": { ico: "settings", tone: "warn" },
  "Security.SessionSettingsUpdated": { ico: "settings", tone: "default" },
  "Security.PasswordSettingsUpdated": { ico: "settings", tone: "warn" },
  "Security.TwoFactorSettingsUpdated": { ico: "settings", tone: "warn" },
  "Daemon.AuthorityAdded": { ico: "shield", tone: "warn" },
  "Daemon.AuthorityRemoved": { ico: "shield", tone: "default" },
  "Node.Created": { ico: "node", tone: "ok" },
  "Node.Updated": { ico: "node", tone: "default" },
  "Node.Deleted": { ico: "trash", tone: "danger" },
  "Node.Paired": { ico: "node", tone: "ok" },
  "Node.KeyTrusted": { ico: "key", tone: "warn" },
  "Setup.Started": { ico: "info", tone: "default" },
  "Setup.CodeRejected": { ico: "alert", tone: "danger" },
  "Setup.Completed": { ico: "check", tone: "ok" },
  "Audit.Pruned": { ico: "trash", tone: "default" }
};
/* Events the panel records about itself rather than about someone. */
const AUDIT_SYSTEM_TYPES = ["Audit.Pruned", "Security.EventsSuppressed"];
const AUDIT_PAGE_SIZE = 50;
const AUDIT_NO_FILTERS = {
  type: "",
  username: "",
  ip: "",
  result: "",
  from: "",
  to: ""
};

/* The start of a local calendar day ("2026-12-13"), as the UTC time the API expects. */
const auditDayStart = (day, addDays = 0) => {
  const [y, m, d] = day.split("-").map(Number);
  return new Date(y, m - 1, d + addDays).toISOString();
};
const auditUrl = (filters, category, cursor) => {
  const p = new URLSearchParams();
  const types = filters.type ? [filters.type] : AUDIT_CATEGORIES[category];
  if (types) p.set("eventType", types.join(","));
  if (filters.username.trim()) p.set("username", filters.username.trim());
  if (filters.ip.trim()) p.set("ipAddress", filters.ip.trim());
  if (filters.result) p.set("success", filters.result === "ok" ? "true" : "false");
  if (filters.from) p.set("from", auditDayStart(filters.from));
  if (filters.to) p.set("to", auditDayStart(filters.to, 1));
  p.set("limit", String(AUDIT_PAGE_SIZE));
  if (cursor) p.set("cursor", cursor);
  return "/api/admin/audit?" + p.toString();
};
const AdminAuditPage = () => {
  const t = useT();
  const h = React.createElement;
  const [cat, setCat] = React.useState("all");
  const [form, setForm] = React.useState(AUDIT_NO_FILTERS);
  const [applied, setApplied] = React.useState(AUDIT_NO_FILTERS);
  const [items, setItems] = React.useState([]);
  const [cursor, setCursor] = React.useState(null);
  const [loading, setLoading] = React.useState(false);
  const [error, setError] = React.useState("");
  const [open, setOpen] = React.useState(null);
  // Only the answer to the latest request counts, however the requests overtake each other.
  const latest = React.useRef(0);
  const load = React.useCallback(async (filters, category, after) => {
    const mine = ++latest.current;
    setLoading(true);
    setError("");
    const res = await window.__hh_api(auditUrl(filters, category, after)).catch(() => null);
    const data = res ? await res.json().catch(() => null) : null;
    if (mine !== latest.current) return;
    setLoading(false);
    if (!res || !res.ok || !data || !Array.isArray(data.items)) {
      setError(data && data.error || t("admin.audit.load_failed"));
      return;
    }
    setItems(prev => after ? [...prev, ...data.items] : data.items);
    setCursor(data.nextCursor || null);
  }, [t]);
  React.useEffect(() => {
    setOpen(null);
    load(applied, cat, null);
  }, [applied, cat, load]);
  const field = k => e => setForm(f => ({
    ...f,
    [k]: e.target.value
  }));
  const apply = e => {
    e.preventDefault();
    setApplied({
      ...form
    });
  };
  const reset = () => {
    setForm(AUDIT_NO_FILTERS);
    setApplied(AUDIT_NO_FILTERS);
  };
  const chooseCategory = k => {
    // A type from another category would match nothing.
    setForm(f => ({
      ...f,
      type: ""
    }));
    setApplied(a => ({
      ...a,
      type: ""
    }));
    setCat(k);
  };
  const exportLoaded = () => {
    const blob = new Blob([JSON.stringify(items, null, 2)], {
      type: "application/json"
    });
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = `audit-log-${new Date().toISOString().slice(0, 10)}.json`;
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
  };
  const typesHere = AUDIT_CATEGORIES[cat] || Object.keys(AUDIT_DECORATION);
  const label = type => t("ev." + type, type);
  const whoOf = ev => ev.actorUsername || ev.username || ev.details && ev.details.username || (AUDIT_SYSTEM_TYPES.includes(ev.eventType) ? "Panel" : "—");
  const targetOf = ev => {
    const target = ev.username || ev.details && ev.details.username;
    return ev.actorUsername && target && target !== ev.actorUsername ? target : null;
  };
  const row = (name, value, mono) => value == null || value === "" ? null : h(React.Fragment, {
    key: name
  }, h("div", {
    style: {
      color: "var(--text-mute)"
    }
  }, name), h("div", {
    className: mono ? "mono" : undefined,
    style: {
      wordBreak: "break-all"
    }
  }, String(value)));
  const detailsOf = ev => h("div", {
    // Selecting text in the details does not close them.
    onClick: e => e.stopPropagation(),
    onKeyDown: e => e.stopPropagation(),
    style: {
      cursor: "auto",
      gridColumn: "2 / 4",
      display: "grid",
      gridTemplateColumns: "minmax(110px, 170px) 1fr",
      gap: "6px 14px",
      fontSize: 12.5,
      background: "var(--surface-2)",
      borderRadius: 8,
      padding: "10px 12px",
      marginTop: 8
    }
  }, row(t("admin.audit.d.time"), fmtAbs(ev.occurredAt) + "  (" + ev.occurredAt + ")", true), row(t("admin.audit.d.type"), ev.eventType, true), row(t("admin.audit.d.result"), ev.success ? t("admin.audit.result.ok") : t("admin.audit.result.failed")), row(t("admin.audit.d.user"), ev.userId ? (ev.username || t("admin.audit.d.gone")) + "  ·  " + ev.userId : null, false), row(t("admin.audit.d.actor"), ev.actorUserId ? (ev.actorUsername || t("admin.audit.d.gone")) + "  ·  " + ev.actorUserId : null, false), row(t("admin.audit.d.ip"), ev.ipAddress, true), row(t("admin.audit.d.agent"), ev.userAgent, true), ...Object.entries(ev.details || {}).map(([k, v]) => row(k, v, true)), row(t("admin.audit.d.id"), ev.id, true));
  return h("div", {
    className: "page"
  }, h("div", {
    className: "page-head"
  }, h("div", null, h("h1", null, t("admin.audit.title")), h("p", {
    className: "lede"
  }, t("admin.audit.lede"))), h("div", {
    className: "page-actions"
  }, h("button", {
    className: "btn",
    disabled: items.length === 0,
    onClick: exportLoaded,
    title: t("admin.audit.export_h")
  }, h(Icon, {
    name: "external",
    size: 14
  }), t("common.export")))), h("div", {
    className: "card flush"
  }, h("div", {
    className: "toolbar"
  }, h("div", {
    className: "seg"
  }, [["all", "admin.audit.filter.all"], ["auth", "admin.audit.filter.auth"], ["security", "admin.audit.filter.security"], ["admin", "admin.audit.filter.admin"], ["system", "admin.audit.filter.system"]].map(([k, key]) => h("button", {
    key: k,
    className: cat === k ? "on" : "",
    onClick: () => chooseCategory(k)
  }, t(key))))), h("form", {
    onSubmit: apply,
    style: {
      display: "grid",
      gridTemplateColumns: "repeat(auto-fit, minmax(150px, 1fr))",
      gap: 10,
      padding: "12px 18px",
      borderBottom: "1px solid var(--line)",
      alignItems: "end"
    }
  }, h("div", {
    className: "field"
  }, h("label", {
    htmlFor: "audit-type"
  }, t("admin.audit.type")), h("select", {
    className: "select",
    id: "audit-type",
    value: form.type,
    onChange: field("type")
  }, h("option", {
    value: ""
  }, t("admin.audit.type.any")), typesHere.map(type => h("option", {
    key: type,
    value: type
  }, label(type))))), h("div", {
    className: "field"
  }, h("label", {
    htmlFor: "audit-user"
  }, t("admin.audit.username")), h("input", {
    className: "input",
    id: "audit-user",
    value: form.username,
    maxLength: 64,
    onChange: field("username")
  })), h("div", {
    className: "field"
  }, h("label", {
    htmlFor: "audit-ip"
  }, t("admin.audit.ip")), h("input", {
    className: "input mono",
    id: "audit-ip",
    value: form.ip,
    maxLength: 45,
    onChange: field("ip")
  })), h("div", {
    className: "field"
  }, h("label", {
    htmlFor: "audit-result"
  }, t("admin.audit.result")), h("select", {
    className: "select",
    id: "audit-result",
    value: form.result,
    onChange: field("result")
  }, h("option", {
    value: ""
  }, t("admin.audit.result.any")), h("option", {
    value: "ok"
  }, t("admin.audit.result.ok")), h("option", {
    value: "failed"
  }, t("admin.audit.result.failed")))), h("div", {
    className: "field"
  }, h("label", {
    htmlFor: "audit-from"
  }, t("admin.audit.from")), h("input", {
    className: "input",
    id: "audit-from",
    type: "date",
    value: form.from,
    max: form.to || undefined,
    onChange: field("from")
  })), h("div", {
    className: "field"
  }, h("label", {
    htmlFor: "audit-to"
  }, t("admin.audit.to")), h("input", {
    className: "input",
    id: "audit-to",
    type: "date",
    value: form.to,
    min: form.from || undefined,
    onChange: field("to")
  })), h("div", {
    style: {
      display: "flex",
      gap: 8
    }
  }, h("button", {
    className: "btn primary",
    type: "submit"
  }, h(Icon, {
    name: "filter",
    size: 13
  }), t("admin.audit.apply")), h("button", {
    className: "btn ghost",
    type: "button",
    onClick: reset
  }, t("admin.audit.reset")))), error && h("div", {
    className: "note danger",
    role: "alert",
    style: {
      margin: "12px 18px"
    }
  }, error), !error && items.length === 0 && !loading ? h(EmptyState, {
    title: t("admin.audit.empty"),
    icon: "info"
  }) : h("div", {
    className: "activity",
    style: {
      padding: "8px 18px"
    }
  }, items.map(ev => {
    const dec = AUDIT_DECORATION[ev.eventType] || {
      ico: "info",
      tone: "default"
    };
    const tone = !ev.success && dec.tone !== "warn" ? "danger" : dec.tone;
    const target = targetOf(ev);
    const isOpen = open === ev.id;
    const toggle = () => setOpen(isOpen ? null : ev.id);
    return h("div", {
      className: "activity-item",
      key: ev.id,
      role: "button",
      tabIndex: 0,
      "aria-expanded": isOpen,
      onClick: toggle,
      onKeyDown: e => {
        if (e.key === "Enter" || e.key === " ") {
          e.preventDefault();
          toggle();
        }
      },
      style: {
        cursor: "pointer"
      }
    }, h("div", {
      className: "dot " + tone
    }, h(Icon, {
      name: dec.ico,
      size: 12
    })), h("div", {
      className: "body"
    }, h("div", null, h("span", {
      className: "who"
    }, whoOf(ev)), " ", label(ev.eventType), target && h(React.Fragment, null, " ", h("span", {
      className: "who"
    }, target))), h("div", {
      className: "meta"
    }, ev.ipAddress, " \xB7 ", fmtAbs(ev.occurredAt), ev.success ? null : " \xB7 " + t("admin.audit.result.failed"))), h("div", {
      className: "time"
    }, fmtAgo(ev.occurredAt)), isOpen && detailsOf(ev));
  })), h("div", {
    style: {
      display: "flex",
      justifyContent: "space-between",
      alignItems: "center",
      padding: "10px 18px 16px",
      fontSize: 12.5,
      color: "var(--text-mute)"
    }
  }, h("span", null, items.length > 0 ? t("admin.audit.shown").replace("{n}", items.length) : ""), loading ? h("span", null, t("admin.audit.loading")) : cursor && h("button", {
    className: "btn",
    onClick: () => load(applied, cat, cursor)
  }, t("admin.audit.more")))));
};

/*  Plugins  */

const AdminPluginsPage = () => {
  const t = useT();
  return /*#__PURE__*/React.createElement("div", {
    className: "page"
  }, /*#__PURE__*/React.createElement("div", {
    className: "page-head"
  }, /*#__PURE__*/React.createElement("div", null, /*#__PURE__*/React.createElement("h1", null, t("admin.plugins.h1")), /*#__PURE__*/React.createElement("p", {
    className: "lede"
  }, t("admin.plugins.lede")))), /*#__PURE__*/React.createElement("div", {
    className: "coming-soon"
  }, /*#__PURE__*/React.createElement("div", {
    className: "ico"
  }, /*#__PURE__*/React.createElement(Icon, {
    name: "rocket",
    size: 16
  })), /*#__PURE__*/React.createElement("div", null, /*#__PURE__*/React.createElement("strong", null, t("admin.plugins.soon.t")), /*#__PURE__*/React.createElement("p", null, t("admin.plugins.soon.b")))), /*#__PURE__*/React.createElement("div", {
    className: "note",
    style: {
      marginTop: 14
    }
  }, /*#__PURE__*/React.createElement(Icon, {
    name: "info",
    size: 13,
    style: {
      verticalAlign: "-2px",
      marginRight: 6,
      color: "var(--text-mute)"
    }
  }), t("admin.plugins.note")));
};

/*  Panel settings  */

const AdminSettingsPage = ({
  defaults,
  onChangeDefaults
}) => {
  const t = useT();
  const [palette, setPalette] = React.useState(defaults.palette);
  const [defaultLang, setDefaultLang] = React.useState(defaults.lang);
  const [saved, setSaved] = React.useState(false);
  const [retentionDays, setRetentionDays] = React.useState("365");
  const [retentionBounds, setRetentionBounds] = React.useState({
    min: 30,
    max: 3650
  });
  const [saveError, setSaveError] = React.useState("");

  React.useEffect(() => {
    fetch("/api/admin/settings/audit", {
      credentials: "same-origin"
    }).then(r => r.ok ? r.json() : null).then(d => {
      if (!d) return;
      setRetentionDays(String(d.retentionDays));
      setRetentionBounds({
        min: d.minRetentionDays,
        max: d.maxRetentionDays
      });
    }).catch(() => {});
  }, []);
  const save = async e => {
    e.preventDefault();
    onChangeDefaults?.({
      palette,
      lang: defaultLang
    });
    setSaveError("");
    const put = (url, body) => window.__hh_api(url, {
      method: "PUT",
      body: JSON.stringify(body)
    });
    const problems = [];
    try {
      const days = parseInt(retentionDays, 10);
      const audit = await put("/api/admin/settings/audit", {
        retentionDays: Number.isFinite(days) ? days : null
      });
      if (!audit.ok) {
        const d = await audit.json().catch(() => null);
        problems.push(d && d.error || t("admin.settings.save_failed"));
      }
    } catch (err) {
      problems.push(t("admin.settings.save_failed"));
    }
    if (problems.length) {
      setSaveError(problems.join(" "));
      return;
    }
    setSaved(true);
    setTimeout(() => setSaved(false), 2500);
  };
  return /*#__PURE__*/React.createElement("div", {
    className: "page",
    style: {
      maxWidth: 880
    }
  }, /*#__PURE__*/React.createElement("div", {
    className: "page-head"
  }, /*#__PURE__*/React.createElement("div", null, /*#__PURE__*/React.createElement("h1", null, t("admin.settings.title")), /*#__PURE__*/React.createElement("p", {
    className: "lede"
  }, t("admin.settings.lede")))), /*#__PURE__*/React.createElement("div", {
    className: "card",
    style: {
      marginBottom: 16
    }
  }, /*#__PURE__*/React.createElement("h3", {
    style: {
      marginTop: 0,
      fontSize: 15
    }
  }, t("admin.settings.lang")), /*#__PURE__*/React.createElement("p", {
    style: {
      color: "var(--text-mute)",
      fontSize: 12.5,
      marginTop: -4
    }
  }, t("admin.settings.lang.h")), /*#__PURE__*/React.createElement("div", {
    style: {
      display: "flex",
      gap: 12,
      marginTop: 12,
      alignItems: "center"
    }
  }, /*#__PURE__*/React.createElement("div", {
    className: "lang-seg"
  }, /*#__PURE__*/React.createElement("button", {
    className: defaultLang === "cs" ? "on" : "",
    onClick: () => setDefaultLang("cs")
  }, "\u010Ce\u0161tina"), /*#__PURE__*/React.createElement("button", {
    className: defaultLang === "en" ? "on" : "",
    onClick: () => setDefaultLang("en")
  }, "English")))), /*#__PURE__*/React.createElement("div", {
    className: "card",
    style: {
      marginBottom: 16
    }
  }, /*#__PURE__*/React.createElement("h3", {
    style: {
      marginTop: 0,
      fontSize: 15
    }
  }, t("admin.settings.theme")), /*#__PURE__*/React.createElement("p", {
    style: {
      color: "var(--text-mute)",
      fontSize: 12.5,
      marginTop: -4
    }
  }, t("admin.settings.theme.h")), /*#__PURE__*/React.createElement("div", {
    style: {
      display: "flex",
      gap: 10,
      marginTop: 14,
      flexWrap: "wrap"
    }
  }, [{
    k: "forest",
    l: "Forest",
    colors: ["#83b06a", "#3b5c2a"]
  }, {
    k: "cobalt",
    l: "Cobalt",
    colors: ["#7fa9f5", "#2849a3"]
  }, {
    k: "ember",
    l: "Ember",
    colors: ["#e89763", "#a14a1f"]
  }, {
    k: "violet",
    l: "Violet",
    colors: ["#c79bf2", "#6b3aa3"]
  }].map(p => /*#__PURE__*/React.createElement("button", {
    key: p.k,
    onClick: () => setPalette(p.k),
    className: "btn",
    style: {
      padding: "10px 14px",
      background: palette === p.k ? "var(--surface-2)" : "var(--surface)",
      borderColor: palette === p.k ? "var(--accent)" : "var(--line)",
      gap: 10
    }
  }, /*#__PURE__*/React.createElement("span", {
    style: {
      display: "flex",
      gap: 2
    }
  }, /*#__PURE__*/React.createElement("span", {
    style: {
      width: 14,
      height: 14,
      borderRadius: "50%",
      background: p.colors[0]
    }
  }), /*#__PURE__*/React.createElement("span", {
    style: {
      width: 14,
      height: 14,
      borderRadius: "50%",
      background: p.colors[1],
      marginLeft: -6,
      border: "1px solid var(--bg)"
    }
  })), p.l)))), /*#__PURE__*/React.createElement("div", {
    className: "card",
    style: {
      marginBottom: 16
    }
  }, /*#__PURE__*/React.createElement("h3", {
    style: {
      marginTop: 0,
      fontSize: 15
    }
  }, t("admin.settings.audit")), /*#__PURE__*/React.createElement("p", {
    style: {
      color: "var(--text-mute)",
      fontSize: 12.5,
      marginTop: -4
    }
  }, t("admin.settings.audit.h").replace("{min}", retentionBounds.min).replace("{max}", retentionBounds.max)), /*#__PURE__*/React.createElement("div", {
    className: "form-grid",
    style: {
      marginTop: 12
    }
  }, /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", {
    htmlFor: "audit-retention"
  }, t("admin.settings.retention_days")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    id: "audit-retention",
    type: "number",
    min: "0",
    max: String(retentionBounds.max),
    value: retentionDays,
    onChange: e => setRetentionDays(e.target.value)
  })))), /*#__PURE__*/React.createElement("div", {
    style: {
      display: "flex",
      justifyContent: "flex-end",
      gap: 10,
      alignItems: "center"
    }
  }, saveError && /*#__PURE__*/React.createElement("span", {
    className: "note danger",
    role: "alert",
    style: {
      fontSize: 12.5
    }
  }, saveError), saved && /*#__PURE__*/React.createElement("span", {
    style: {
      fontSize: 12.5,
      color: "var(--ok-2)"
    }
  }, /*#__PURE__*/React.createElement(Icon, {
    name: "check",
    size: 12,
    style: {
      verticalAlign: "-2px",
      marginRight: 4
    }
  }), t("admin.settings.saved")), /*#__PURE__*/React.createElement("button", {
    className: "btn primary",
    onClick: save
  }, t("btn.save"))), /*#__PURE__*/React.createElement(LockoutSettingsCard, null), /*#__PURE__*/React.createElement(TwoFactorSettingsCard, null), /*#__PURE__*/React.createElement(PasswordSettingsCard, null), /*#__PURE__*/React.createElement(SessionSettingsCard, null), /*#__PURE__*/React.createElement(DaemonAuthoritiesCard, null));
};

/* What happens after failed sign-ins. Saved on its own, and only what was changed: a value that is
   not set here keeps following the configuration. */
const LockoutSettingsCard = () => {
  const t = useT();
  const h = React.createElement;
  const [settings, setSettings] = React.useState(null);
  const [form, setForm] = React.useState({});
  const [busy, setBusy] = React.useState(false);
  const [note, setNote] = React.useState(null);
  const apply = d => {
    setSettings(d);
    /* What is typed is text; everything else stays as it is. */
    setForm(Object.fromEntries(Object.keys(d.defaults).map(k => [k, typeof d[k] === "number" ? String(d[k]) : d[k]])));
  };
  React.useEffect(() => {
    window.__hh_api("/api/admin/settings/lockout").then(r => r.ok ? r.json() : null).then(d => d && apply(d)).catch(() => {});
  }, []);
  if (!settings) return null;
  const set = (k, v) => setForm(f => ({
    ...f,
    [k]: v
  }));
  const changes = {};
  Object.keys(settings.defaults).forEach(k => {
    const number = typeof settings[k] === "number";
    const value = number ? form[k].trim() === "" ? null : Number(form[k]) : form[k];
    if (value !== settings[k]) changes[k] = value;
  });
  const save = async body => {
    if (busy) return;
    setBusy(true);
    setNote(null);
    const res = await window.__hh_api("/api/admin/settings/lockout", {
      method: "PUT",
      body: JSON.stringify(body)
    }).catch(() => null);
    const data = res ? await res.json().catch(() => ({})) : {};
    setBusy(false);
    if (res && res.ok) apply(data);
    setNote(res && res.ok ? {
      tone: "success",
      text: t("admin.settings.saved")
    } : {
      tone: "danger",
      text: data.error || t("admin.settings.save_failed")
    });
  };
  const submit = e => {
    e.preventDefault();
    save(changes);
  };
  const number = (k, disabled) => {
    const bounds = settings.bounds[k];
    return h("div", {
      className: "field",
      key: k
    }, h("label", {
      htmlFor: "lockout-" + k
    }, t("admin.lockout." + k)), h("input", {
      className: "input",
      id: "lockout-" + k,
      type: "number",
      min: String(bounds.min),
      max: String(bounds.max),
      required: true,
      disabled,
      value: form[k],
      onChange: e => set(k, e.target.value)
    }), h("span", {
      className: "help"
    }, t("admin.lockout.range").replace("{min}", bounds.min).replace("{max}", bounds.max).replace("{default}", settings.defaults[k])));
  };
  const check = k => h("label", {
    className: "check"
  }, h("input", {
    type: "checkbox",
    id: "lockout-" + k,
    checked: form[k],
    onChange: e => set(k, e.target.checked)
  }), h("span", null, t("admin.lockout." + k)));
  const section = (title, text, ...children) => h("div", {
    style: {
      marginTop: 18
    }
  }, h("h4", {
    style: {
      fontSize: 13.5,
      margin: "0 0 4px"
    }
  }, t(title)), text && h("p", {
    style: {
      color: "var(--text-mute)",
      fontSize: 12.5,
      margin: "0 0 10px"
    }
  }, t(text)), ...children);
  const grid = (...children) => h("div", {
    className: "form-grid",
    style: {
      marginTop: 10
    }
  }, ...children);
  const delays = form.mode === "delay";
  return h("div", {
    className: "card",
    style: {
      marginTop: 16
    }
  }, h("h3", {
    style: {
      marginTop: 0,
      fontSize: 15
    }
  }, t("admin.lockout.title")), h("p", {
    style: {
      color: "var(--text-mute)",
      fontSize: 12.5,
      marginTop: -4
    }
  }, t("admin.lockout.h")), h("form", {
    onSubmit: submit
  }, grid(h("div", {
    className: "field"
  }, h("label", {
    htmlFor: "lockout-mode"
  }, t("admin.lockout.mode")), h("select", {
    className: "select",
    id: "lockout-mode",
    value: form.mode,
    onChange: e => set("mode", e.target.value)
  }, h("option", {
    value: "lock"
  }, t("admin.lockout.mode.lock")), h("option", {
    value: "delay"
  }, t("admin.lockout.mode.delay"))), h("span", {
    className: "help"
  }, t(delays ? "admin.lockout.mode.delay.h" : "admin.lockout.mode.lock.h"))), number("windowMinutes")), delays && grid(number("delaySeconds"), number("maxDelaySeconds")), section("admin.lockout.address", "admin.lockout.address.h", grid(number("maxFailedAttempts"), !delays && number("lockoutMinutes"))), section("admin.lockout.account", "admin.lockout.account.h", check("accountLimitEnabled"), form.accountLimitEnabled ? grid(number("accountMaxFailedAttempts"), !delays && number("accountLockoutMinutes")) : h("div", {
    className: "note warn",
    role: "status",
    style: {
      marginTop: 10
    }
  }, t("admin.lockout.account.off"))), section("admin.lockout.known", "admin.lockout.known.h", check("trustKnownAddresses"), h("p", {
    className: "help",
    style: {
      color: "var(--text-mute)",
      fontSize: 12,
      margin: "4px 0 0"
    }
  }, t("admin.lockout.trustKnownAddresses.h")), grid(number("knownAddressDays", !form.trustKnownAddresses)), h("div", {
    style: {
      marginTop: 14
    }
  }, check("trustDevices")), grid(number("deviceDays", !form.trustDevices), number("deviceMaxFailedAttempts", !form.trustDevices), number("deviceLockoutMinutes", !form.trustDevices))), note && h("div", {
    className: "note " + note.tone,
    role: note.tone === "danger" ? "alert" : "status",
    style: {
      marginTop: 12
    }
  }, note.text), h("div", {
    style: {
      display: "flex",
      justifyContent: "flex-end",
      gap: 10,
      marginTop: 12
    }
  }, !settings.isDefault && h("button", {
    className: "btn",
    type: "button",
    disabled: busy,
    onClick: () => save({
      useDefault: true
    })
  }, t("admin.lockout.reset")), h("button", {
    className: "btn primary",
    type: "submit",
    disabled: busy || Object.keys(changes).length === 0
  }, t("btn.save")))));
};

/* Whether administrators have their rights only with two-factor authentication. Saved on its own. */
const TwoFactorSettingsCard = () => {
  const t = useT();
  const h = React.createElement;
  const [settings, setSettings] = React.useState(null);
  const [required, setRequired] = React.useState(false);
  const [busy, setBusy] = React.useState(false);
  const [note, setNote] = React.useState(null);
  const apply = d => {
    setSettings(d);
    setRequired(d.requiredForAdmins);
  };
  React.useEffect(() => {
    window.__hh_api("/api/admin/settings/two-factor").then(r => r.ok ? r.json() : null).then(d => d && apply(d)).catch(() => {});
  }, []);
  const save = async e => {
    e.preventDefault();
    if (busy) return;
    setBusy(true);
    setNote(null);
    const res = await window.__hh_api("/api/admin/settings/two-factor", {
      method: "PUT",
      body: JSON.stringify({
        requiredForAdmins: required
      })
    }).catch(() => null);
    const data = res ? await res.json().catch(() => ({})) : {};
    setBusy(false);
    if (res && res.ok) apply(data);
    setNote(res && res.ok ? {
      tone: "success",
      text: t("admin.settings.saved")
    } : {
      tone: "danger",
      text: data.failure === "TwoFactorNeeded" ? t("admin.twofa.own_first") : data.error || t("admin.settings.save_failed")
    });
  };
  return settings && h("div", {
    className: "card",
    style: {
      marginTop: 16
    }
  }, h("h3", {
    style: {
      marginTop: 0,
      fontSize: 15
    }
  }, t("twofa.title")), h("p", {
    style: {
      color: "var(--text-mute)",
      fontSize: 12.5,
      marginTop: -4
    }
  }, t("admin.twofa.h")), note && h("div", {
    className: "note " + note.tone,
    role: note.tone === "danger" ? "alert" : "status",
    style: {
      marginBottom: 12
    }
  }, note.text), h("form", {
    onSubmit: save
  }, h("label", {
    className: "check"
  }, h("input", {
    type: "checkbox",
    id: "two-factor-required",
    checked: required,
    disabled: !settings.ownIsOn && !settings.requiredForAdmins,
    onChange: e => setRequired(e.target.checked)
  }), t("admin.twofa.require")), !settings.ownIsOn && !settings.requiredForAdmins && h("div", {
    className: "note",
    style: {
      marginTop: 12
    }
  }, t("admin.twofa.own_first")), h("div", {
    style: {
      display: "flex",
      justifyContent: "flex-end",
      marginTop: 12
    }
  }, h("button", {
    className: "btn primary",
    type: "submit",
    disabled: busy || required === settings.requiredForAdmins
  }, t("btn.save")))));
};

/* The shortest password that can be set. Saved on its own, like the sessions below. */
const PasswordSettingsCard = () => {
  const t = useT();
  const h = React.createElement;
  const [settings, setSettings] = React.useState(null);
  const [length, setLength] = React.useState("");
  const [busy, setBusy] = React.useState(false);
  const [note, setNote] = React.useState(null);
  const apply = d => {
    setSettings(d);
    setLength(String(d.minLength));
    /* The other forms of this page ask for it too. */
    if (window.CURRENT_USER) window.CURRENT_USER.passwordMinLength = d.minLength;
  };
  React.useEffect(() => {
    window.__hh_api("/api/admin/settings/passwords").then(r => r.ok ? r.json() : null).then(d => d && apply(d)).catch(() => {});
  }, []);
  const save = async body => {
    if (busy) return;
    setBusy(true);
    setNote(null);
    const res = await window.__hh_api("/api/admin/settings/passwords", {
      method: "PUT",
      body: JSON.stringify(body)
    }).catch(() => null);
    const data = res ? await res.json().catch(() => ({})) : {};
    setBusy(false);
    if (res && res.ok) apply(data);
    setNote(res && res.ok ? {
      tone: "success",
      text: t("admin.settings.saved")
    } : {
      tone: "danger",
      text: data.error || t("admin.settings.save_failed")
    });
  };
  const wanted = parseInt(length, 10);
  const submit = e => {
    e.preventDefault();
    save({
      minLength: Number.isFinite(wanted) ? wanted : null
    });
  };
  return settings && h("div", {
    className: "card",
    style: {
      marginTop: 16
    }
  }, h("h3", {
    style: {
      marginTop: 0,
      fontSize: 15
    }
  }, t("admin.passwords.title")), h("p", {
    style: {
      color: "var(--text-mute)",
      fontSize: 12.5,
      marginTop: -4
    }
  }, t("admin.passwords.h")), note && h("div", {
    className: "note " + note.tone,
    role: note.tone === "danger" ? "alert" : "status",
    style: {
      marginBottom: 12
    }
  }, note.text), h("form", {
    onSubmit: submit
  }, h("div", {
    className: "form-grid",
    style: {
      marginTop: 12
    }
  }, h("div", {
    className: "field"
  }, h("label", {
    htmlFor: "password-min-length"
  }, t("admin.passwords.min")), h("input", {
    className: "input",
    id: "password-min-length",
    type: "number",
    min: String(settings.lowestMinLength),
    max: String(settings.highestMinLength),
    required: true,
    value: length,
    onChange: e => setLength(e.target.value)
  }), h("span", {
    className: "help"
  }, t("admin.passwords.min.h").replace("{min}", settings.lowestMinLength).replace("{max}", settings.highestMinLength).replace("{default}", settings.defaultMinLength)))), wanted < settings.shortMinLength && h("div", {
    className: "note warn",
    role: "status",
    style: {
      marginTop: 12
    }
  }, t("admin.passwords.short").replace("{short}", settings.shortMinLength)), h("div", {
    style: {
      display: "flex",
      justifyContent: "flex-end",
      gap: 10,
      marginTop: 12
    }
  }, !settings.isDefault && h("button", {
    className: "btn",
    type: "button",
    disabled: busy,
    onClick: () => save({
      useDefault: true
    })
  }, t("admin.passwords.reset").replace("{default}", settings.defaultMinLength)), h("button", {
    className: "btn primary",
    type: "submit",
    disabled: busy
  }, t("btn.save")))));
};

/* Sessions: how long they last, also without activity, whether users may stay signed in, and who may not.
   Saved on their own, like the certificate authorities below. */
const SessionSettingsCard = () => {
  const t = useT();
  const h = React.createElement;
  const [hours, setHours] = React.useState("168");
  /* Empty, so the form cannot be saved, until the settings are loaded: 0 would turn it off. */
  const [idle, setIdle] = React.useState("");
  const [allowed, setAllowed] = React.useState(true);
  const [bounds, setBounds] = React.useState({
    min: 1,
    max: 2160,
    idleMin: 5,
    idleMax: 1440
  });
  const [users, setUsers] = React.useState([]);
  const [groups, setGroups] = React.useState([]);
  const [kind, setKind] = React.useState("users");
  const [name, setName] = React.useState("");
  const [busy, setBusy] = React.useState(false);
  const [note, setNote] = React.useState(null);
  const apply = d => {
    setHours(String(d.lifetimeHours));
    setIdle(String(d.idleTimeoutMinutes));
    setAllowed(!!d.staySignedInAllowed);
    setBounds({
      min: d.minLifetimeHours,
      max: d.maxLifetimeHours,
      idleMin: d.minIdleTimeoutMinutes,
      idleMax: d.maxIdleTimeoutMinutes
    });
    setUsers(d.deniedUsers || []);
    setGroups(d.deniedGroups || []);
  };
  const load = React.useCallback(async () => {
    const res = await window.__hh_api("/api/admin/settings/sessions").catch(() => null);
    if (res && res.ok) apply(await res.json());
  }, []);
  React.useEffect(() => {
    load();
  }, [load]);
  const flash = (tone, text) => {
    setNote({
      tone,
      text
    });
    setTimeout(() => setNote(null), 5000);
  };
  const save = async e => {
    e.preventDefault();
    if (busy) return;
    setBusy(true);
    const n = parseInt(hours, 10);
    const res = await window.__hh_api("/api/admin/settings/sessions", {
      method: "PUT",
      body: JSON.stringify({
        lifetimeHours: Number.isFinite(n) ? n : null,
        staySignedInAllowed: allowed,
        idleTimeoutMinutes: parseInt(idle, 10)
      })
    }).catch(() => null);
    setBusy(false);
    const data = res ? await res.json().catch(() => ({})) : {};
    if (res && res.ok) {
      apply(data);
      flash("success", t("admin.settings.saved"));
    } else {
      flash("danger", data.error || t("admin.settings.save_failed"));
    }
  };
  const setException = async (k, n, allow) => {
    const res = await window.__hh_api(`/api/admin/settings/sessions/${k}/${encodeURIComponent(n)}`, {
      method: "PUT",
      body: JSON.stringify({
        allowed: allow
      })
    }).catch(() => null);
    const data = res ? await res.json().catch(() => ({})) : {};
    if (res && res.ok) {
      if (!allow) setName("");
      load();
    } else {
      flash("danger", data.error || t("admin.groups.action_failed", "The action failed."));
    }
  };
  const add = e => {
    e.preventDefault();
    if (!name.trim()) return;
    setException(kind, name.trim(), false);
  };
  const rows = [...users.map(u => ({
    kind: "users",
    key: "u" + u.id,
    name: u.username
  })), ...groups.map(g => ({
    kind: "groups",
    key: "g" + g.id,
    name: g.name
  }))];
  return h("div", {
    className: "card",
    style: {
      marginTop: 16
    }
  }, h("h3", {
    style: {
      marginTop: 0,
      fontSize: 15
    }
  }, t("admin.sessions.title")), h("p", {
    style: {
      color: "var(--text-mute)",
      fontSize: 12.5,
      marginTop: -4
    }
  }, t("admin.sessions.h")), note && h("div", {
    className: "note " + note.tone,
    role: note.tone === "danger" ? "alert" : undefined,
    style: {
      marginBottom: 12
    }
  }, note.text), h("form", {
    onSubmit: save
  }, h("div", {
    className: "form-grid",
    style: {
      marginTop: 12
    }
  }, h("div", {
    className: "field"
  }, h("label", {
    htmlFor: "session-hours"
  }, t("admin.sessions.lifetime")), h("input", {
    className: "input",
    id: "session-hours",
    type: "number",
    min: String(bounds.min),
    max: String(bounds.max),
    value: hours,
    onChange: e => setHours(e.target.value)
  }), h("span", {
    className: "help"
  }, t("admin.sessions.lifetime.h").replace("{max}", bounds.max))), h("div", {
    className: "field"
  }, h("label", {
    htmlFor: "session-idle"
  }, t("admin.sessions.idle")), h("input", {
    className: "input",
    id: "session-idle",
    type: "number",
    required: true,
    min: "0",
    max: String(bounds.idleMax),
    value: idle,
    onChange: e => setIdle(e.target.value)
  }), h("span", {
    className: "help"
  }, t("admin.sessions.idle.h").replace("{min}", bounds.idleMin).replace("{max}", bounds.idleMax))), h("div", {
    className: "field",
    style: {
      justifyContent: "center"
    }
  }, h("label", {
    className: "check"
  }, h("input", {
    type: "checkbox",
    checked: allowed,
    onChange: e => setAllowed(e.target.checked)
  }), h("span", null, t("admin.sessions.allow"))))), h("div", {
    style: {
      display: "flex",
      justifyContent: "flex-end",
      marginTop: 12
    }
  }, h("button", {
    className: "btn primary",
    type: "submit",
    disabled: busy
  }, t("btn.save")))), h("h4", {
    style: {
      fontSize: 13.5,
      margin: "18px 0 4px"
    }
  }, t("admin.sessions.denied")), h("p", {
    style: {
      color: "var(--text-mute)",
      fontSize: 12.5,
      marginTop: 0
    }
  }, t("admin.sessions.denied.h")), rows.length === 0 ? h("p", {
    style: {
      fontSize: 13,
      color: "var(--text-mute)"
    }
  }, t("admin.sessions.denied.empty")) : h("table", {
    className: "table",
    style: {
      marginBottom: 12
    }
  }, h("tbody", null, rows.map(r => h("tr", {
    key: r.key
  }, h("td", null, t(r.kind === "users" ? "admin.sessions.user" : "admin.sessions.group")), h("td", {
    className: "mono"
  }, r.name), h("td", {
    className: "actions"
  }, h("button", {
    className: "btn ghost sm",
    onClick: () => setException(r.kind, r.name, true)
  }, t("admin.sessions.allow_again"))))))), h("form", {
    onSubmit: add,
    className: "form-grid",
    style: {
      gridTemplateColumns: "minmax(120px, 180px) 1fr auto",
      alignItems: "end"
    }
  }, h("div", {
    className: "field"
  }, h("label", {
    htmlFor: "session-except-kind"
  }, t("admin.sessions.kind")), h("select", {
    className: "select",
    id: "session-except-kind",
    value: kind,
    onChange: e => setKind(e.target.value)
  }, h("option", {
    value: "users"
  }, t("admin.sessions.user")), h("option", {
    value: "groups"
  }, t("admin.sessions.group")))), h("div", {
    className: "field"
  }, h("label", {
    htmlFor: "session-except-name"
  }, t("admin.sessions.name")), h("input", {
    className: "input",
    id: "session-except-name",
    value: name,
    maxLength: 64,
    onChange: e => setName(e.target.value)
  })), h("button", {
    className: "btn",
    type: "submit"
  }, t("admin.sessions.deny"))));
};

/* Certificate authorities whose certificates the panel accepts from daemons, besides pinned keys.
   Saved on their own, straight away, unlike the settings above. */
const DaemonAuthoritiesCard = () => {
  const t = useT();
  const h = React.createElement;
  const [items, setItems] = React.useState([]);
  const [name, setName] = React.useState("");
  const [pem, setPem] = React.useState("");
  const [busy, setBusy] = React.useState(false);
  const [note, setNote] = React.useState(null);
  const load = React.useCallback(async () => {
    const res = await window.__hh_api("/api/admin/daemon-authorities").catch(() => null);
    if (res && res.ok) setItems(await res.json());
  }, []);
  React.useEffect(() => {
    load();
  }, [load]);
  const flash = (tone, text) => {
    setNote({
      tone,
      text
    });
    setTimeout(() => setNote(null), 5000);
  };
  const pickFile = e => {
    const file = e.target.files && e.target.files[0];
    if (!file) return;
    const reader = new FileReader();
    reader.onload = () => {
      setPem(String(reader.result || ""));
      if (!name) setName(file.name.replace(/\.(pem|crt|cer)$/i, ""));
    };
    reader.readAsText(file);
  };
  const add = async e => {
    e.preventDefault();
    if (busy) return;
    if (!name.trim() || !pem.trim()) {
      flash("danger", t("admin.ca.required"));
      return;
    }
    if (pem.includes("PRIVATE KEY")) {
      flash("danger", t("node.trust.private_key"));
      return;
    }
    setBusy(true);
    const res = await window.__hh_api("/api/admin/daemon-authorities", {
      method: "POST",
      body: JSON.stringify({
        name: name.trim(),
        certificate: pem
      })
    }).catch(() => null);
    setBusy(false);
    const data = res ? await res.json().catch(() => ({})) : {};
    if (res && res.ok) {
      setName("");
      setPem("");
      flash("success", t("admin.ca.added"));
      load();
    } else {
      flash("danger", data.error || t("admin.groups.action_failed", "The action failed."));
    }
  };
  const remove = async item => {
    if (!window.confirm(t("admin.ca.remove_confirm").replace("{name}", item.name))) return;
    const res = await window.__hh_api(`/api/admin/daemon-authorities/${encodeURIComponent(item.id)}`, {
      method: "DELETE"
    }).catch(() => null);
    if (res && res.ok) flash("success", t("admin.ca.removed"));else flash("danger", t("admin.groups.action_failed", "The action failed."));
    load();
  };
  return h("div", {
    className: "card",
    style: {
      marginTop: 16
    }
  }, h("h3", {
    style: {
      marginTop: 0,
      fontSize: 15
    }
  }, t("admin.ca.title")), h("p", {
    style: {
      color: "var(--text-mute)",
      fontSize: 12.5,
      marginTop: -4
    }
  }, t("admin.ca.h")), note && h("div", {
    className: "note " + note.tone,
    style: {
      marginBottom: 12
    }
  }, note.text), items.length === 0 ? h("p", {
    style: {
      fontSize: 13,
      color: "var(--text-mute)"
    }
  }, t("admin.ca.empty")) : h("table", {
    className: "table",
    style: {
      marginBottom: 12
    }
  }, h("thead", null, h("tr", null, h("th", null, t("admin.ca.name")), h("th", null, t("admin.ca.subject")), h("th", null, t("admin.ca.expires")), h("th", null))), h("tbody", null, items.map(item => h("tr", {
    key: item.id
  }, h("td", null, h("div", {
    className: "stack"
  }, h("strong", {
    style: {
      fontWeight: 600
    }
  }, item.name), h("span", {
    className: "sub mono",
    style: {
      wordBreak: "break-all"
    }
  }, item.fingerprint))), h("td", {
    className: "mono",
    style: {
      fontSize: 12
    }
  }, item.subject), h("td", {
    className: "mono"
  }, item.notAfter ? new Date(item.notAfter).toISOString().slice(0, 10) : "—"), h("td", {
    className: "actions"
  }, h("button", {
    className: "btn ghost sm",
    onClick: () => remove(item),
    title: t("admin.ca.remove"),
    "aria-label": t("admin.ca.remove")
  }, h(Icon, {
    name: "trash",
    size: 14
  }))))))), h("form", {
    onSubmit: add,
    className: "form-grid"
  }, h("div", {
    className: "field"
  }, h("label", null, t("admin.ca.name")), h("input", {
    className: "input",
    value: name,
    maxLength: 100,
    onChange: e => setName(e.target.value)
  })), h("div", {
    className: "field"
  }, h("label", null, t("admin.ca.file")), h("input", {
    className: "input",
    type: "file",
    accept: ".pem,.crt,.cer,application/x-pem-file",
    onChange: pickFile
  })), h("div", {
    className: "field full"
  }, h("label", null, t("admin.ca.pem")), h("textarea", {
    className: "input mono",
    rows: "5",
    value: pem,
    onChange: e => setPem(e.target.value),
    placeholder: "-----BEGIN CERTIFICATE-----",
    spellCheck: false
  }), h("span", {
    className: "help"
  }, t("admin.ca.pem.h"))), h("div", {
    className: "full",
    style: {
      display: "flex",
      justifyContent: "flex-end"
    }
  }, h("button", {
    className: "btn primary",
    type: "submit",
    disabled: busy
  }, t("admin.ca.add")))));
};
Object.assign(window, {
  AdminUsersPage,
  AdminGroupsPage,
  AdminPermissionsPage,
  AdminAuditPage,
  AdminPluginsPage,
  AdminSettingsPage
});