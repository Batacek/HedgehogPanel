/* Generated from JSX via Babel (preset: react); this file is the source of record. */
/* Account settings — first/last name, password, two-factor authentication, language. */

/* Why a new password cannot be sent as it is, or null. The server checks it again and has the last
   word; this only answers at once, in the user's language. */
const newPasswordProblem = (t, password, repeated) => {
  const min = window.CURRENT_USER?.passwordMinLength || 1;
  if (password !== repeated) return t("acct.pw_mismatch");
  if (!password.trim()) return t("acct.pw_blank");
  if (password.length < min) return t("acct.pw_short").replace("{min}", min);
  return null;
};

/* Two-factor authentication: turning it on with an authenticator app, new recovery codes and turning
   it off. The secret and the recovery codes are only ever kept in this component, never in an address
   or the browser's storage. */
const TwoFactorCard = ({
  user,
  onChanged
}) => {
  const t = useT();
  const h = React.createElement;
  const [status, setStatus] = React.useState(null);
  /* null, "password" (turning on, first step), "scan" (second step), "renew" or "disable". */
  const [step, setStep] = React.useState(null);
  const [setup, setSetup] = React.useState(null);
  const [password, setPassword] = React.useState("");
  const [code, setCode] = React.useState("");
  const [recoveryCodes, setRecoveryCodes] = React.useState(null);
  const [note, setNote] = React.useState(null);
  const [busy, setBusy] = React.useState(false);
  const load = () => window.__hh_api("/api/account/two-factor").then(r => r.ok ? r.json() : null).then(d => d && setStatus(d)).catch(() => {});
  React.useEffect(() => {
    load();
  }, []);
  const go = next => {
    setStep(next);
    setSetup(null);
    setPassword("");
    setCode("");
    setNote(null);
  };
  const send = async (path, body) => {
    if (busy) return null;
    setBusy(true);
    setNote(null);
    const res = await window.__hh_api("/api/account/two-factor/" + path, {
      method: "POST",
      body: JSON.stringify(body)
    }).catch(() => null);
    const data = res ? await res.json().catch(() => ({})) : {};
    setBusy(false);
    if (res && res.ok) return data;
    if (res && res.status === 401) {
      window.__hh_to_login();
      return null;
    }
    const failure = data.failure || (res && res.status === 429 ? "TooManyAttempts" : null);
    const minutes = Math.ceil((data.retryAfterSeconds || 0) / 60);
    setNote({
      tone: "danger",
      text: (failure ? t("twofa.failed." + failure, data.error) : data.error || t("twofa.failed")) + (minutes ? " " + t("twofa.wait").replace("{min}", minutes) : "")
    });
    /* Starting again is all that helps. */
    if (failure === "SetupExpired") {
      setSetup(null);
      setStep("password");
      setPassword("");
      setCode("");
    }
    return null;
  };
  const submit = async e => {
    e.preventDefault();
    if (step === "password") {
      const data = await send("setup", {
        currentPassword: password
      });
      if (!data) return;
      setSetup(data);
      setPassword("");
      setStep("scan");
      return;
    }
    const data = step === "scan" ? await send("enable", {
      setup: setup.setup,
      code
    }) : await send(step === "renew" ? "recovery-codes" : "disable", {
      currentPassword: password,
      code
    });
    if (!data) return;
    const done = step;
    go(null);
    setNote({
      tone: "success",
      text: t("twofa.done." + done)
    });
    setRecoveryCodes(data.recoveryCodes || null);
    load();
    /* The answer brought the cookie of a new session; what the user may do can be different now. */
    onChanged?.();
  };
  const download = () => {
    const url = URL.createObjectURL(new Blob([t("twofa.codes.file").replace("{user}", user.username) + "\n\n" + recoveryCodes.join("\n") + "\n"], {
      type: "text/plain"
    }));
    const a = document.createElement("a");
    a.href = url;
    a.download = "hedgehog-recovery-codes.txt";
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
  };
  const button = (label, onClick, tone) => h("button", {
    className: "btn " + (tone || ""),
    type: "button",
    onClick
  }, label);
  const field = (id, label, value, onChange, props, help) => h("div", {
    className: "field"
  }, h("label", {
    htmlFor: id
  }, label), h("input", {
    className: "input",
    id,
    required: true,
    value,
    onChange: e => onChange(e.target.value),
    ...props
  }), help && h("span", {
    className: "help"
  }, help));
  const codeField = () => field("twofa-code", t("twofa.code"), code, setCode, {
    autoComplete: "one-time-code",
    /* A recovery code has letters too; it is not one that turns this on. */
    inputMode: step === "scan" ? "numeric" : "text",
    maxLength: step === "scan" ? 10 : 32,
    spellCheck: false,
    autoFocus: step === "scan"
  }, step !== "scan" && t("twofa.code.h"));
  const passwordField = () => field("twofa-password", t("acct.cur_pw"), password, setPassword, {
    type: "password",
    autoComplete: "current-password",
    autoFocus: true
  });
  if (!status) return null;
  return h("div", {
    className: "card",
    id: "two-factor",
    style: {
      marginBottom: 16
    }
  }, h("h3", {
    style: {
      marginTop: 0,
      fontSize: 16,
      display: "flex",
      gap: 10,
      alignItems: "center"
    }
  }, t("twofa.title"), h(Pill, {
    tone: status.enabled ? "ok" : "default",
    dot: true
  }, t(status.enabled ? "twofa.on" : "twofa.off"))), h("p", {
    style: {
      fontSize: 12.5,
      color: "var(--text-mute)",
      marginTop: -2
    }
  }, status.enabled ? t("twofa.h.on").replace("{since}", fmtAbs(status.enabledAt)).replace("{n}", status.recoveryCodesLeft) : t("twofa.h.off")), note && h("div", {
    className: "note " + note.tone,
    role: note.tone === "danger" ? "alert" : "status",
    style: {
      marginBottom: 12
    }
  }, note.text), recoveryCodes ? h("div", null, h("div", {
    className: "note warn"
  }, t("twofa.codes.h")), h("pre", {
    className: "recovery-codes"
  }, recoveryCodes.join("\n")), h("div", {
    className: "twofa-actions"
  }, button(t("twofa.codes.download"), download), button(t("twofa.codes.saved"), () => {
    setRecoveryCodes(null);
    setNote(null);
  }, "primary"))) : step ? h("form", {
    onSubmit: submit
  }, h("input", {
    // Tells password managers whose password this is.
    type: "text",
    autoComplete: "username",
    value: user.username,
    readOnly: true,
    hidden: true
  }), step === "scan" ? h("div", {
    className: "twofa-setup"
  }, h("svg", {
    viewBox: `0 0 ${setup.qr.size} ${setup.qr.size}`,
    role: "img",
    "aria-label": t("twofa.qr"),
    shapeRendering: "crispEdges"
  }, h("rect", {
    width: setup.qr.size,
    height: setup.qr.size,
    fill: "#fff"
  }), h("path", {
    d: setup.qr.path,
    fill: "#000"
  })), h("div", null, h("p", null, t("twofa.scan")), h("p", null, t("twofa.scan.manual")), h("code", {
    className: "twofa-secret"
  }, setup.secret.match(/.{1,4}/g).join(" ")), codeField())) : h("div", {
    className: "form-grid"
  }, passwordField(), step !== "password" && codeField()), step === "disable" && h("p", {
    style: {
      fontSize: 12.5,
      color: "var(--text-mute)"
    }
  }, t("twofa.disable.h")), h("div", {
    className: "twofa-actions"
  }, button(t("btn.cancel"), () => go(null)), h("button", {
    className: "btn " + (step === "disable" ? "danger" : "primary"),
    type: "submit",
    disabled: busy
  }, t("twofa.submit." + step)))) : h("div", {
    className: "twofa-actions"
  }, status.enabled ? h(React.Fragment, null, status.required ? h("span", {
    className: "help"
  }, t("twofa.required")) : button(t("twofa.submit.disable"), () => go("disable")), button(t("twofa.submit.renew"), () => go("renew"))) : button(t("twofa.turn_on"), () => go("password"), "primary")));
};

/* What the owner of the account should know wherever they are in the panel. */
const AccountNotices = ({
  onNav
}) => {
  const t = useT();
  const h = React.createElement;
  const me = window.CURRENT_USER || {};
  /* Up to which wrong code the user has said that it was their own. */
  const [seen, setSeen] = React.useState(() => window.localStorage.getItem("hp-wrong-codes-seen"));
  const latest = me.twoFactor?.lastWrongCodeAt;
  const notice = (key, tone, text, ...actions) => h("div", {
    key,
    className: "note account-notice " + tone,
    role: "status"
  }, h("span", null, text), ...actions);
  const toAccount = label => h("button", {
    className: "btn sm",
    onClick: () => onNav("account")
  }, label);
  return h(React.Fragment, null, me.adminRightsWithheld && notice("withheld", "warn", t("twofa.withheld"), toAccount(t("twofa.turn_on"))), me.twoFactor?.wrongCodes > 0 && latest !== seen && notice("wrong", "danger", t("twofa.wrong_codes").replace("{n}", me.twoFactor.wrongCodes).replace("{when}", fmtAbs(latest)), toAccount(t("acct.section.password")), h("button", {
    className: "btn sm",
    onClick: () => {
      window.localStorage.setItem("hp-wrong-codes-seen", latest);
      setSeen(latest);
    }
  }, t("twofa.wrong_codes.mine"))), me.twoFactor?.fewRecoveryCodes && notice("few", "warn", t("twofa.few_codes").replace("{n}", me.twoFactor.recoveryCodesLeft), toAccount(t("twofa.submit.renew"))));
};

const AccountPage = ({
  user,
  onUpdateUser,
  onChanged
}) => {
  const t = useT();
  const [lang, setLang] = useLang();
  const [first, setFirst] = React.useState(user.firstname || "");
  const [middle, setMiddle] = React.useState(user.middlename || "");
  const [last, setLast] = React.useState(user.lastname || "");
  const [profileSaved, setProfileSaved] = React.useState(false);
  const [curPw, setCurPw] = React.useState("");
  const [newPw, setNewPw] = React.useState("");
  const [confPw, setConfPw] = React.useState("");
  const [pwMsg, setPwMsg] = React.useState(null);
  const [pwBusy, setPwBusy] = React.useState(false);
  const saveProfile = e => {
    e.preventDefault();
    onUpdateUser?.({
      firstname: first,
      middlename: middle,
      lastname: last
    });
    setProfileSaved(true);
    setTimeout(() => setProfileSaved(false), 2500);
  };
  const changePw = async e => {
    e.preventDefault();
    if (pwBusy) return;
    const problem = newPasswordProblem(t, newPw, confPw);
    if (problem) {
      setPwMsg({
        tone: "danger",
        text: problem
      });
      return;
    }
    setPwBusy(true);
    setPwMsg(null);
    const res = await window.__hh_api("/api/account/password", {
      method: "POST",
      body: JSON.stringify({
        currentPassword: curPw,
        newPassword: newPw
      })
    }).catch(() => null);
    const data = res ? await res.json().catch(() => ({})) : {};
    setPwBusy(false);
    if (res && res.status === 401) {
      window.__hh_to_login();
      return;
    }
    if (!res || !res.ok) {
      const failure = data.failure || (res && res.status === 429 ? "TooManyAttempts" : null);
      setPwMsg({
        tone: "danger",
        text: failure ? t("acct.pw_failed." + failure, data.error) : data.error || t("acct.pw_failed")
      });
      return;
    }
    /* The answer brought the cookie of a new session, so this browser goes on. */
    setPwMsg({
      tone: "success",
      text: t("acct.pw_changed")
    });
    setCurPw("");
    setNewPw("");
    setConfPw("");
    onChanged?.();
  };
  return /*#__PURE__*/React.createElement("div", {
    className: "page",
    style: {
      maxWidth: 880
    }
  }, /*#__PURE__*/React.createElement("div", {
    className: "page-head"
  }, /*#__PURE__*/React.createElement("div", null, /*#__PURE__*/React.createElement("h1", null, t("acct.title")), /*#__PURE__*/React.createElement("p", {
    className: "lede"
  }, t("acct.lede")))), /*#__PURE__*/React.createElement("div", {
    className: "card",
    style: {
      marginBottom: 16
    }
  }, /*#__PURE__*/React.createElement("div", {
    style: {
      display: "flex",
      gap: 18,
      marginBottom: 18
    }
  }, /*#__PURE__*/React.createElement(Avatar, {
    name: `${first} ${last}`,
    size: 56
  }), /*#__PURE__*/React.createElement("div", null, /*#__PURE__*/React.createElement("h3", {
    style: {
      margin: 0,
      fontSize: 16
    }
  }, t("acct.section.profile")), /*#__PURE__*/React.createElement("div", {
    style: {
      fontSize: 12.5,
      color: "var(--text-mute)",
      marginTop: 4
    }
  }, t("acct.profile.hint")))), /*#__PURE__*/React.createElement("form", {
    onSubmit: saveProfile
  }, /*#__PURE__*/React.createElement("div", {
    className: "form-grid"
  }, /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", null, t("acct.username")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    value: user.username,
    disabled: true,
    style: {
      fontFamily: "var(--font-mono)",
      opacity: 0.7
    }
  })), /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", null, t("acct.email")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    value: user.email,
    disabled: true,
    style: {
      opacity: 0.7
    }
  }))), /*#__PURE__*/React.createElement("div", {
    className: "form-grid cols-3",
    style: {
      marginTop: 14
    }
  }, /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", null, t("acct.firstname")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    value: first,
    onChange: e => setFirst(e.target.value)
  })), /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", null, t("acct.middlename")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    value: middle,
    onChange: e => setMiddle(e.target.value)
  })), /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", null, t("acct.lastname")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    value: last,
    onChange: e => setLast(e.target.value)
  }))), /*#__PURE__*/React.createElement("div", {
    style: {
      display: "flex",
      gap: 10,
      alignItems: "center",
      marginTop: 16,
      justifyContent: "flex-end"
    }
  }, profileSaved && /*#__PURE__*/React.createElement("span", {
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
  }), t("acct.saved")), /*#__PURE__*/React.createElement("button", {
    className: "btn primary",
    type: "submit"
  }, t("btn.save"))))), /*#__PURE__*/React.createElement("div", {
    className: "card",
    style: {
      marginBottom: 16
    }
  }, /*#__PURE__*/React.createElement("h3", {
    style: {
      marginTop: 0,
      fontSize: 16
    }
  }, t("acct.section.password")), /*#__PURE__*/React.createElement("p", {
    style: {
      fontSize: 12.5,
      color: "var(--text-mute)",
      marginTop: -2
    }
  }, t("acct.password.hint").replace("{min}", window.CURRENT_USER?.passwordMinLength ?? "?")), /*#__PURE__*/React.createElement("form", {
    onSubmit: changePw,
    style: {
      marginTop: 12
    }
  }, pwMsg && /*#__PURE__*/React.createElement("div", {
    className: "note " + pwMsg.tone,
    role: pwMsg.tone === "danger" ? "alert" : "status",
    style: {
      marginBottom: 12
    }
  }, pwMsg.text), /*#__PURE__*/React.createElement("input", {
    // Tells password managers which account the new password belongs to.
    type: "text",
    autoComplete: "username",
    value: user.username,
    readOnly: true,
    hidden: true
  }), /*#__PURE__*/React.createElement("div", {
    className: "form-grid cols-3"
  }, /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", {
    htmlFor: "acct-cur-pw"
  }, t("acct.cur_pw")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    id: "acct-cur-pw",
    type: "password",
    value: curPw,
    onChange: e => setCurPw(e.target.value),
    autoComplete: "current-password"
  })), /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", {
    htmlFor: "acct-new-pw"
  }, t("acct.new_pw")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    id: "acct-new-pw",
    type: "password",
    value: newPw,
    onChange: e => setNewPw(e.target.value),
    autoComplete: "new-password"
  })), /*#__PURE__*/React.createElement("div", {
    className: "field"
  }, /*#__PURE__*/React.createElement("label", {
    htmlFor: "acct-confirm-pw"
  }, t("acct.confirm_pw")), /*#__PURE__*/React.createElement("input", {
    className: "input",
    id: "acct-confirm-pw",
    type: "password",
    value: confPw,
    onChange: e => setConfPw(e.target.value),
    autoComplete: "new-password"
  }))), /*#__PURE__*/React.createElement("div", {
    style: {
      display: "flex",
      justifyContent: "flex-end",
      marginTop: 14
    }
  }, /*#__PURE__*/React.createElement("button", {
    className: "btn primary",
    type: "submit",
    disabled: pwBusy || !curPw || !newPw || !confPw
  }, /*#__PURE__*/React.createElement(Icon, {
    name: "key",
    size: 13
  }), t(pwBusy ? "acct.pw_busy" : "acct.section.password"))))), /*#__PURE__*/React.createElement(TwoFactorCard, {
    user: user,
    onChanged: onChanged
  }), /*#__PURE__*/React.createElement("div", {
    className: "card"
  }, /*#__PURE__*/React.createElement("h3", {
    style: {
      marginTop: 0,
      fontSize: 16
    }
  }, t("acct.section.language")), /*#__PURE__*/React.createElement("p", {
    style: {
      fontSize: 12.5,
      color: "var(--text-mute)",
      marginTop: -2
    }
  }, t("acct.lang.hint")), /*#__PURE__*/React.createElement("div", {
    style: {
      display: "flex",
      gap: 14,
      marginTop: 14,
      alignItems: "center"
    }
  }, /*#__PURE__*/React.createElement("label", {
    style: {
      fontSize: 13,
      fontWeight: 500
    }
  }, t("acct.lang.label")), /*#__PURE__*/React.createElement("div", {
    className: "lang-seg"
  }, /*#__PURE__*/React.createElement("button", {
    className: lang === "cs" ? "on" : "",
    onClick: () => setLang("cs")
  }, "\u010Ce\u0161tina"), /*#__PURE__*/React.createElement("button", {
    className: lang === "en" ? "on" : "",
    onClick: () => setLang("en")
  }, "English")))));
};
window.AccountPage = AccountPage;
window.AccountNotices = AccountNotices;