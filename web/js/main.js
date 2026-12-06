// Bootstrap: load state from native, render, and route every interaction
// through one delegated listener (§3.1).

import { copyTargets, projectSources } from './screens/definitionSources.js';
import { invoke, on, isStubbed } from './ipc.js';
import {
  setState,
  setRenderer,
  getState,
  setCellBusy,
  emptyDraft,
  draftFromServer,
  needsMatrixWriteConfirmation,
  matrixUndoPlan,
  clientNames,
  visibleServers,
  isRepositoryOnly,
  setToolOpen,
  recordSheetInput,
} from './state.js';
import { render as renderMatrix, restartableClientIds } from './screens/matrix.js';
import { diagnosticReport } from './screens/serverDetail.js';
import { activityReport } from './screens/activity.js';
import { formatTokens } from './dom.js';
import { settlePostMutationRefresh } from './postMutation.js';
import { createInterfaceFailureGuard, loadFailureError } from './support.js';

const root = document.getElementById('app');
const SIDEBAR_DEFAULT = 196;
const SIDEBAR_MIN = 170;
const SIDEBAR_MAX = 480;

let renderedSheetSubject = null;
let returnFocus = null;

function applySidebarWidth(width) {
  const numeric = Number(width);
  const kept = Math.min(SIDEBAR_MAX, Math.max(SIDEBAR_MIN,
    Number.isFinite(numeric) ? Math.round(numeric) : SIDEBAR_DEFAULT));
  document.documentElement.style.setProperty('--sidebar-width', `${kept}px`);
  return kept;
}

function currentSidebarWidth() {
  const inline = Number.parseFloat(
    document.documentElement.style.getPropertyValue('--sidebar-width'),
  );
  return Number.isFinite(inline)
    ? inline
    : applySidebarWidth(getState().settings?.sidebarWidth ?? SIDEBAR_DEFAULT);
}

async function commitSidebarWidth(width) {
  const kept = applySidebarWidth(width);
  try {
    const settings = await invoke('settings.setSidebarWidth', { width: kept });
    applySidebarWidth(settings.sidebarWidth);
    setState({ settings });
  } catch (error) {
    reportFailure(error);
    applySidebarWidth(getState().settings?.sidebarWidth ?? SIDEBAR_DEFAULT);
  }
}

// Remember the focused control before replacing its part of the screen.
setRenderer((state, changes) => {
  const focused = focusSnapshot();
  const subject = focusSubject(state.sheet);
  const opening = subject !== null && renderedSheetSubject === null;
  const replacing = subject !== null && renderedSheetSubject !== null && subject !== renderedSheetSubject;
  const closing = subject === null && renderedSheetSubject !== null;

  if (opening) returnFocus = focused;
  renderMatrix(root, changes);

  if (opening || replacing) {
    focusSheet();
  } else if (closing) {
    restoreFocus(returnFocus);
    returnFocus = null;
  } else if (!restoreFocus(focused) && subject !== null && focused?.insideSheet) {
    // A form step legitimately removes its invoker (catalog → form). Put the
    // user at the first field instead of dropping focus back on the document.
    focusSheet(true);
  }
  renderedSheetSubject = subject;
});

// An unhandled script error or promise rejection shows the same recovery screen
// as a failed first load, with generic text only: the exception itself is never
// rendered, stored or sent (§7.14, support.js).
const interfaceGuard = createInterfaceFailureGuard((changes) => setState(changes));
window.addEventListener('error', (event) => interfaceGuard.error(event));
window.addEventListener('unhandledrejection', () => interfaceGuard.rejection());

function focusSubject(current) {
  if (!current) return null;
  return [current.kind, current.serverId, current.clientId, current.routeId, current.secretId, current.profileId, current.mode]
    .filter(Boolean)
    .join(':');
}

function focusSnapshot() {
  const active = document.activeElement;
  if (!(active instanceof HTMLElement) || !root.contains(active)) return null;
  return {
    tagName: active.tagName,
    dataset: { ...active.dataset },
    text: active.tagName === 'BUTTON' ? active.textContent : null,
    selectionStart: active.selectionStart,
    selectionEnd: active.selectionEnd,
    insideSheet: Boolean(active.closest('.sheet')),
  };
}

function restoreFocus(snapshot) {
  if (!snapshot?.dataset.action) return false;
  // With a dialog open, focus belongs inside it: a control behind the backdrop is
  // not somewhere keyboard focus may land.
  if (!snapshot.insideSheet && getState().sheet) return false;
  // Keys that describe a control's current state rather than which control it is.
  // A toggle's `data-enabled` flips on every write and a check button's label goes
  // "Checking…" and back, so matching on them lost focus after the very action the
  // user had just taken (windows audit W6).
  const volatileKeys = new Set(['enabled', 'state', 'previousState']);
  const entries = Object.entries(snapshot.dataset).filter(([key]) => !volatileKeys.has(key));
  // The toolbar band sits beside `#body`, so searching only `#body` lost the filter
  // field after every keystroke (audit W1). Search the whole root, but when a sheet is
  // open only inside it, and never inside it when focus was outside it.
  const scope = snapshot.insideSheet ? root.querySelector('.sheet') ?? root : root;
  const matches = [...scope.querySelectorAll('[data-action]')].filter(
    (node) =>
      (snapshot.insideSheet || !node.closest('.sheet')) &&
      node.tagName === snapshot.tagName &&
      entries.every(([key, value]) => node.dataset[key] === value),
  );
  // The inspector and the detail sheet render the same controls for one server
  // (§7.1.2), so the identity match can land on the inert copy behind an open sheet;
  // that is why the scope above is restricted. Prefer the same label when several
  // controls share an identity.
  const candidate =
    matches.find((node) => snapshot.text === null || node.textContent === snapshot.text) ??
    matches[0];
  if (!(candidate instanceof HTMLElement)) return false;
  if (candidate === document.activeElement) return true;

  candidate.focus({ preventScroll: true });
  if (
    typeof snapshot.selectionStart === 'number' &&
    typeof snapshot.selectionEnd === 'number' &&
    typeof candidate.setSelectionRange === 'function'
  ) {
    candidate.setSelectionRange(snapshot.selectionStart, snapshot.selectionEnd);
  }
  return true;
}

function focusSheet(preferField = false) {
  const panel = root.querySelector('.sheet');
  if (!(panel instanceof HTMLElement)) return;
  const field = preferField
    ? panel.querySelector('.sheet-body input:not(:disabled), .sheet-body select:not(:disabled), .sheet-body textarea:not(:disabled)')
    : null;
  (field instanceof HTMLElement ? field : panel).focus({ preventScroll: true });
}

async function load() {
  interfaceGuard.reset();
  setState({ phase: 'loading', error: null });
  try {
    const [app, settings, state, backups, catalog, profiles] = await Promise.all([
      invoke('app.info'),
      invoke('settings.get'),
      invoke('state.get'),
      invoke('backups.list', { clientID: null }),
      invoke('catalog.list'),
      invoke('profiles.list'),
    ]);
    applyTheme(settings.theme);
    applySidebarWidth(settings.sidebarWidth);
    setState({ phase: 'ready', app, settings, backups, catalog, profiles, ...state });
    // The automatic check starts only after the normal state projection is ready;
    // a network failure is intentionally silent in the web layer.
    void checkForUpdates(false);
  } catch (error) {
    setState({ phase: 'error', error: loadFailureError(error) });
  }
}

function supportsUpdates(current = getState()) {
  return current.app?.capabilities?.includes('updates') === true;
}

async function checkForUpdates(force) {
  const current = getState();
  if (!supportsUpdates(current) || current.updateChecking) return;

  setState({ updateChecking: true });
  try {
    const result = await invoke('updates.check', { force });
    const changes = { update: result, updatePackage: null, updateProgress: null };
    if (force) {
      changes.updateDismissed = result.status !== 'updateAvailable';
      if (result.status === 'upToDate') {
        changes.notice = {
          kind: 'info',
          message: `Kytto is up to date (${result.currentVersion}).`,
        };
      }
    }
    setState(changes);
  } catch (error) {
    // Automatic checks are best-effort. Forced checks are user intent and use the
    // same ordinary notice surface as every other recoverable command failure.
    if (force) setState({ notice: { kind: 'error', message: error.message } });
  } finally {
    setState({ updateChecking: false });
  }
}

async function downloadUpdate() {
  setState({ updateProgress: { phase: 'starting', progress: 0, bytesReceived: 0, totalBytes: null } });
  try {
    const packageInfo = await invoke('updates.download');
    setState({ updatePackage: packageInfo, updateProgress: null, updateDismissed: false });
  } catch (error) {
    setState({ updateProgress: null, notice: { kind: 'error', message: error.message } });
  }
}

async function installUpdate() {
  setState({ updateProgress: { phase: 'verifying', progress: null, bytesReceived: 0, totalBytes: null } });
  try {
    const token = getState().updatePackage?.token;
    if (!token) throw new Error('Download an update before installing it.');
    await invoke('updates.install', { token });
    setState({ updateProgress: null, notice: { kind: 'info', message: 'The update installer was started.' } });
  } catch (error) {
    setState({ updateProgress: null, notice: { kind: 'error', message: error.message } });
  }
}

async function refresh() {
  try {
    const [state, backups] = await Promise.all([
      invoke('discovery.refresh'),
      invoke('backups.list', { clientID: null }),
    ]);
    setState({ backups, ...state });
    await reloadActivePanel();
  } catch (error) {
    setState({ notice: { kind: 'error', message: error.message } });
  }
}

/**
 * Panels whose data is not part of the state reply. Without this, Refresh (or a
 * config changed on disk) left Secrets, Profiles and Activity showing what was
 * true before — and acting on a row that no longer exists fails natively.
 */
async function reloadActivePanel() {
  switch (getState().panel) {
    case 'secrets': return reloadSecrets();
    case 'profiles': return reloadProfiles();
    case 'activity': return reloadActivity();
    default: return undefined;
  }
}

/** Applies whatever the native side says the world now looks like. */
function applyState(state) {
  if (!state) return;
  setState(state);
  // A sheet about a server that just disappeared (removed in its client, or
  // renamed elsewhere) renders nothing; left in state it would swallow Escape and
  // keep focus "in a sheet" that is not on screen.
  const { sheet, servers } = getState();
  if (sheet && !sheet.busy && sheet.serverId && !servers.some((server) => server.id === sheet.serverId)) {
    setState({ sheet: null });
  }
}

async function reloadBackups() {
  setState({ backups: await invoke('backups.list', { clientID: null }) });
}

async function reloadProfiles() {
  setState({ profiles: await invoke('profiles.list') });
}

async function reloadActivity() {
  setState({ activity: await invoke('activity.list') });
}

const postMutationRefreshers = {
  Backups: reloadBackups,
  Profiles: reloadProfiles,
  Secrets: reloadSecrets,
};

async function refreshAfterMutation(labels, notice) {
  const refreshes = labels.map((label) => ({
    label,
    run: postMutationRefreshers[label],
  }));
  const settledNotice = await settlePostMutationRefresh(notice, refreshes);
  setState({ notice: settledNotice });
}

// MARK: - Read, preview and import tools

function writableTargetIDs() {
  return getState().clients
    .filter((client) => !client.isReadOnly && client.state !== 'notInstalled')
    .map((client) => client.id);
}

function openAgentImport() {
  setState({
    sheet: {
      kind: 'agentImport',
      prompt: null,
      json: '',
      clientIDs: writableTargetIDs(),
      preview: null,
      busy: false,
      error: null,
    },
  });
  void loadAgentImportPrompt();
}

async function loadAgentImportPrompt() {
  const current = getState().sheet;
  if (current?.kind !== 'agentImport') return;
  setState({ sheet: { ...current, busy: true, error: null } });
  try {
    const result = await invoke('imports.prompt');
    const sheet = getState().sheet;
    if (sheet?.kind === 'agentImport') setState({ sheet: { ...sheet, prompt: result.prompt, busy: false } });
  } catch (error) {
    const sheet = getState().sheet;
    if (sheet?.kind === 'agentImport') setState({ sheet: { ...sheet, busy: false, error: error.message } });
  }
}

async function previewAgentImport() {
  const current = getState().sheet;
  if (current?.kind !== 'agentImport') return;
  if (!current.json?.trim()) {
    setState({ sheet: { ...current, error: 'Paste strict JSON before previewing the import.' } });
    return;
  }
  if ((current.clientIDs ?? []).length === 0) {
    setState({ sheet: { ...current, error: 'Choose at least one built-in client as an import target.' } });
    return;
  }
  setState({ sheet: { ...current, busy: true, error: null } });
  try {
    const preview = await invoke('imports.preview', {
      json: current.json,
      clientIDs: current.clientIDs,
    });
    const sheet = getState().sheet;
    if (sheet?.kind === 'agentImport') setState({ sheet: { ...sheet, preview, busy: false } });
  } catch (error) {
    const sheet = getState().sheet;
    if (sheet?.kind === 'agentImport') setState({ sheet: { ...sheet, preview: null, busy: false, error: error.message } });
  }
}

async function submitAgentImport() {
  const current = getState().sheet;
  if (current?.kind !== 'agentImport' || !current.preview) return;
  setState({ sheet: { ...current, busy: true, error: null } });
  try {
    const result = await invoke('imports.import', {
      json: current.json,
      clientIDs: current.clientIDs,
    });
    applyState(result.state);
    const notice = {
      kind: result.warnings?.length ? 'warning' : 'info',
      message: `Imported ${result.importedServerNames.length} server${result.importedServerNames.length === 1 ? '' : 's'} into ${result.changedClientIDs.length} client${result.changedClientIDs.length === 1 ? '' : 's'}.`,
    };
    setState({
      sheet: null,
      notice,
    });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    const sheet = getState().sheet;
    if (sheet?.kind === 'agentImport') setState({ sheet: { ...sheet, busy: false, error: error.message } });
  }
}

function openLibrary() {
  setState({
    sheet: {
      kind: 'library',
      sessionID: null,
      displayName: null,
      candidates: null,
      selectedCandidateID: null,
      clientIDs: writableTargetIDs(),
      preview: null,
      warnings: [],
      busy: false,
      error: null,
    },
  });
}

async function chooseLibraryDirectory() {
  const current = getState().sheet;
  if (current?.kind !== 'library') return;
  setState({ sheet: { ...current, busy: true, error: null } });
  try {
    const selection = await invoke('library.chooseDirectory');
    const sheet = getState().sheet;
    if (sheet?.kind !== 'library') return;
    if (!selection) {
      setState({ sheet: { ...sheet, busy: false } });
      return;
    }
    setState({
      sheet: {
        ...sheet,
        sessionID: selection.sessionID,
        displayName: selection.displayName,
        candidates: null,
        selectedCandidateID: null,
        preview: null,
        warnings: [],
        busy: false,
      },
    });
    await scanLibrary();
  } catch (error) {
    const sheet = getState().sheet;
    if (sheet?.kind === 'library') setState({ sheet: { ...sheet, busy: false, error: error.message } });
  }
}

async function scanLibrary() {
  const current = getState().sheet;
  if (current?.kind !== 'library' || !current.sessionID) return;
  setState({ sheet: { ...current, busy: true, error: null } });
  try {
    const result = await invoke('library.scan', { path: current.sessionID });
    const sheet = getState().sheet;
    if (sheet?.kind === 'library') setState({ sheet: { ...sheet, candidates: result.candidates, warnings: result.warnings, preview: null, busy: false } });
  } catch (error) {
    const sheet = getState().sheet;
    if (sheet?.kind === 'library') setState({ sheet: { ...sheet, busy: false, error: error.message } });
  }
}

function selectLibraryCandidate(candidateID) {
  const current = getState().sheet;
  if (current?.kind !== 'library') return;
  setState({ sheet: { ...current, selectedCandidateID: candidateID, preview: null, error: null } });
}

async function previewLibrary() {
  const current = getState().sheet;
  if (current?.kind !== 'library' || !current.sessionID || !current.selectedCandidateID) return;
  if ((current.clientIDs ?? []).length === 0) {
    setState({ sheet: { ...current, error: 'Choose at least one built-in client as an import target.' } });
    return;
  }
  setState({ sheet: { ...current, busy: true, error: null } });
  try {
    const preview = await invoke('library.preview', {
      path: current.sessionID,
      candidateID: current.selectedCandidateID,
      clientIDs: current.clientIDs,
    });
    const sheet = getState().sheet;
    if (sheet?.kind === 'library') setState({ sheet: { ...sheet, preview, busy: false } });
  } catch (error) {
    const sheet = getState().sheet;
    if (sheet?.kind === 'library') setState({ sheet: { ...sheet, preview: null, busy: false, error: error.message } });
  }
}

async function submitLibrary() {
  const current = getState().sheet;
  if (current?.kind !== 'library' || !current.preview) return;
  setState({ sheet: { ...current, busy: true, error: null } });
  try {
    const result = await invoke('library.import', {
      path: current.sessionID,
      candidateID: current.selectedCandidateID,
      clientIDs: current.clientIDs,
    });
    applyState(result.state);
    const notice = {
      kind: result.warnings?.length ? 'warning' : 'info',
      message: `Imported “${result.serverName}” into ${result.changedClientIDs.length} client${result.changedClientIDs.length === 1 ? '' : 's'}.`,
    };
    setState({
      sheet: null,
      notice,
    });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    const sheet = getState().sheet;
    if (sheet?.kind === 'library') setState({ sheet: { ...sheet, busy: false, error: error.message } });
  }
}

function openSkills() {
  setState({
    sheet: {
      kind: 'skills',
      sessionID: null,
      displayName: null,
      skills: null,
      warnings: [],
      busy: true,
      error: null,
    },
  });
  void inventorySkills(null);
}

async function chooseSkillsDirectory() {
  const current = getState().sheet;
  if (current?.kind !== 'skills') return;
  setState({ sheet: { ...current, busy: true, error: null } });
  try {
    const selection = await invoke('skills.chooseDirectory');
    const sheet = getState().sheet;
    if (sheet?.kind !== 'skills') return;
    if (!selection) {
      setState({ sheet: { ...sheet, busy: false } });
      return;
    }
    setState({ sheet: { ...sheet, sessionID: selection.sessionID, displayName: selection.displayName, skills: null, warnings: [], busy: false } });
    await inventorySkills(selection.sessionID);
  } catch (error) {
    const sheet = getState().sheet;
    if (sheet?.kind === 'skills') setState({ sheet: { ...sheet, busy: false, error: error.message } });
  }
}

async function inventorySkills(sessionID) {
  const current = getState().sheet;
  if (current?.kind !== 'skills') return;
  setState({ sheet: { ...current, busy: true, error: null } });
  try {
    const result = await invoke('skills.inventory', { workspacePath: sessionID });
    const sheet = getState().sheet;
    if (sheet?.kind === 'skills') setState({ sheet: { ...sheet, skills: result.skills, warnings: result.warnings, busy: false } });
  } catch (error) {
    const sheet = getState().sheet;
    if (sheet?.kind === 'skills') setState({ sheet: { ...sheet, busy: false, error: error.message } });
  }
}

async function checkLatestProvenance(serverID) {
  const checking = new Set(getState().provenanceChecking);
  checking.add(serverID);
  setState({ provenanceChecking: checking });
  try {
    const result = await invoke('provenance.checkLatest', { serverID });
    applyState(result.state);
    setState({ notice: { kind: 'info', message: `Checked the latest known version for this server.` } });
  } catch (error) {
    reportFailure(error);
  } finally {
    const next = new Set(getState().provenanceChecking);
    next.delete(serverID);
    setState({ provenanceChecking: next });
  }
}

// MARK: - Portable setup (§7.13)

// File choosers and every secret, URL and path are native: the page asks for an
// export or a preview, and learns only counts, names and the opaque id of a plan
// that native code is holding.
async function exportSetup() {
  if (getState().setupBusy) return;
  setState({ setupBusy: true });
  try {
    const result = await invoke('setup.export');
    if (!result?.cancelled) {
      const servers = `${result.serverCount} server${result.serverCount === 1 ? '' : 's'}`;
      const profiles = `${result.profileCount} profile${result.profileCount === 1 ? '' : 's'}`;
      setState({
        notice: {
          kind: result.warnings?.length ? 'warning' : 'info',
          message: `Exported ${servers} and ${profiles}. ${(result.warnings ?? []).join(' ')}`.trim(),
        },
      });
    }
  } catch (error) {
    reportFailure(error);
  } finally {
    setState({ setupBusy: false });
  }
}

async function previewSetupImport() {
  if (getState().setupBusy) return;
  setState({ setupBusy: true });
  try {
    const preview = await invoke('setup.previewImport');
    // Null is the person cancelling a native dialog, which is not worth a sheet.
    if (preview?.id) setState({ sheet: { kind: 'portableImport', preview, busy: false, error: null } });
  } catch (error) {
    reportFailure(error);
  } finally {
    setState({ setupBusy: false });
  }
}

async function applySetupImport() {
  const current = getState().sheet;
  if (current?.kind !== 'portableImport' || current.busy) return;
  const request = beginSheetRequest();
  try {
    applyState(await invoke('setup.applyImport', { previewID: current.preview.id }));
    setState({ sheet: null });
    await refreshAfterMutation(['Backups', 'Profiles'], {
      kind: 'info',
      message: 'Setup imported. New server definitions are disabled; review each server before enabling it.',
    });
  } catch (error) {
    // The native plan is single-use and is spent even when applying fails, so a
    // retry button here could only ever answer "stale preview".
    if (getState().sheet?.kind === 'portableImport') {
      setState({
        sheet: null,
        notice: { kind: 'error', message: `${error.message} Nothing was imported. Choose the setup file again to retry.` },
      });
    } else {
      failSheetRequest(request, error);
    }
  }
}

/**
 * Closes the open sheet the way Cancel, Escape and the backdrop all do. An import
 * preview also releases its native plan — and with it the values typed into the
 * native dialog — so dismissing it never leaves them waiting to expire.
 */
function closeCurrentSheet() {
  const current = getState().sheet;
  if (current?.busy) return;
  setState({ sheet: null });
  if (current?.kind === 'portableImport') {
    void invoke('setup.discardImport', { previewID: current.preview.id }).catch(reportFailure);
  }
}

// MARK: - Profiles

function openProfileEditor(profile = null) {
  setState({
    sheet: {
      kind: 'profileEditor',
      mode: profile ? 'edit' : 'create',
      profileId: profile?.id ?? null,
      name: profile?.name ?? '',
      serverIDs: [...(profile?.serverIDs ?? [])],
      tokenBudget: profile?.tokenBudget ?? null,
      busy: false,
      error: null,
    },
  });
}

async function saveProfile() {
  const current = getState().sheet;
  if (current?.busy) return;
  const request = beginSheetRequest();
  try {
    const payload = { name: current.name, serverIDs: current.serverIDs, tokenBudget: current.tokenBudget };
    const profiles = current.mode === 'edit'
      ? await invoke('profiles.update', { profileID: current.profileId, ...payload })
      : await invoke('profiles.create', payload);
    setState({
      profiles,
      sheet: null,
      notice: { kind: 'info', message: `Saved profile “${current.name.trim()}”.` },
    });
  } catch (error) {
    failSheetRequest(request, error);
  }
}

function defaultProfileClient(state) {
  return (
    state.clients.find((client) => !client.isReadOnly && client.state === 'ready') ??
    state.clients.find((client) => !client.isReadOnly && client.state === 'noConfig') ??
    state.clients.find((client) => !client.isReadOnly && client.state === 'orphanedConfig') ??
    null
  );
}

async function applyProfile(profileId, clientId) {
  if (getState().sheet?.busy) return;
  const request = beginSheetRequest({});
  try {
    const result = await invoke('profiles.apply', { profileID: profileId, clientID: clientId });
    applyState(result.state);
    const changed = result.enabledCount + result.disabledCount;
    const skipped = result.failures.length;
    // A profile is applied one server at a time, so a failure leaves the client
    // between two profiles. The notice says why, and offers both ways out: finish
    // it, or go back to where it started.
    const reason = skipped === 1 ? ` (${firstLine(result.failures[0].message).replace(/\.$/, '')})` : '';
    const skippedNames = `${skipped} server${skipped === 1 ? '' : 's'} skipped — ${result.failures.map((failure) => failure.serverName).join(', ')}${reason}.`;
    const applied = result.applied ?? [];
    const notice = {
      kind: skipped > 0 ? 'warning' : 'info',
      message: skipped > 0
        ? changed > 0
          ? `Applied “${result.profileName}” only in part: ${changed} change${changed === 1 ? '' : 's'} made, ${skippedNames}`
          : `“${result.profileName}” was not applied: ${skippedNames}`
        : changed > 0
          ? `Applied “${result.profileName}”: ${result.enabledCount} enabled, ${result.disabledCount} switched off.`
          : `This client already matched “${result.profileName}”.`,
      ...(skipped > 0
        ? { action: { label: 'Try again', action: 'retry-profile-apply', profileId, clientId } }
        : {}),
      ...(applied.length > 0
        ? {
            secondaryAction: {
              label: skipped > 0 ? 'Undo the changes' : 'Undo',
              action: 'revert-profile-apply',
              clientId,
              changes: JSON.stringify(applied),
            },
          }
        : {}),
    };
    setState({
      sheet: null,
      notice,
    });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    closeSheetAfterFailure(request, error);
  }
}

/// Applying is idempotent — only what still differs is switched — so trying again
/// after a partial apply finishes it without touching what worked.
async function retryProfileApply(profileId, clientId) {
  setState({ notice: null });
  await refresh();
  try {
    const result = await invoke('profiles.apply', { profileID: profileId, clientID: clientId });
    applyState(result.state);
    const skipped = result.failures.length;
    const notice = skipped > 0
      ? {
          kind: 'warning',
          message: `“${result.profileName}” is still not fully applied: ${result.failures.map((failure) => `${failure.serverName} (${firstLine(failure.message)})`).join('; ')}.`,
        }
      : { kind: 'info', message: `“${result.profileName}” is now fully applied.` };
    setState({ notice });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    reportFailure(error);
  }
}

async function revertProfileApply(clientId, changesJSON) {
  let changes;
  try {
    changes = JSON.parse(changesJSON);
  } catch {
    return;
  }
  if (!Array.isArray(changes)) return;
  setState({ notice: null });
  try {
    const result = await invoke('profiles.revertApply', { clientID: clientId, changes });
    applyState(result.state);
    const failed = result.failures.length;
    const notice = failed > 0
      ? {
          kind: 'warning',
          message: `Put back ${result.revertedCount} of ${changes.length} changes. Not undone: ${result.failures.map((failure) => `${failure.serverName} (${firstLine(failure.message)})`).join('; ')}.`,
        }
      : {
          kind: 'info',
          message: result.revertedCount > 0
            ? `Undid the profile: ${result.revertedCount} server${result.revertedCount === 1 ? '' : 's'} put back as ${result.revertedCount === 1 ? 'it was' : 'they were'}.`
            : 'Those servers were already changed again, so nothing was undone.',
        };
    setState({ notice });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    reportFailure(error);
  }
}

// MARK: - Gateway

async function openGatewayPreview(serverId, clientId) {
  try {
    const preview = await invoke('gateway.preview', { serverID: serverId, clientID: clientId });
    setState({ sheet: { kind: 'gatewayPreview', preview, busy: false, error: null } });
  } catch (error) {
    reportFailure(error);
  }
}

async function enableGateway(serverId, clientId, routeId) {
  if (getState().sheet?.busy) return;
  const request = beginSheetRequest();
  try {
    const result = await invoke('gateway.enable', {
      serverID: serverId,
      clientID: clientId,
      routeID: routeId,
    });
    applyState(result.state);
    const notice = {
      kind: 'info',
      message: `Gateway mode is active for “${result.route.serverName}”. Restart the client to use the new route.`,
    };
    setState({
      sheet: null,
      notice,
    });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    failSheetRequest(request, error);
  }
}

async function restoreGateway(routeId) {
  if (getState().sheet?.busy) return;
  const request = beginSheetRequest();
  try {
    const result = await invoke('gateway.restore', { routeID: routeId });
    applyState(result.state);
    const notice = restoredNotice(result);
    setState({
      sheet: null,
      notice,
    });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    failSheetRequest(request, error);
  }
}

/// A restore that had to rebuild the definition says which values are missing: the
/// server is back in Direct mode but will not authenticate until they are entered again.
function restoredNotice(result) {
  const missing = result.missingEnvironmentKeys ?? [];
  if (missing.length === 0) {
    return {
      kind: 'info',
      message: `Restored Direct mode for “${result.route.serverName}”. Restart the client to load the original definition.`,
    };
  }
  return {
    kind: 'warning',
    message: `Restored Direct mode for “${result.route.serverName}”, but the stored original could not be read, so Kytto rebuilt it without ${missing.join(', ')}. Edit the server and enter ${missing.length === 1 ? 'that value' : 'those values'} again.`,
  };
}

async function repairGatewayRoute(routeId) {
  if (getState().gatewayRepairBusyRouteID) return;
  setState({ gatewayRepairBusyRouteID: routeId });
  try {
    const result = await invoke('gateway.repair', { routeID: routeId });
    applyState(result.state);
    const notice = {
      kind: 'info',
      message: `Repaired the Gateway route for “${result.route.serverName}”. Restart the client to start it through this copy of Kytto.`,
    };
    setState({ notice });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    reportFailure(error);
  } finally {
    setState({ gatewayRepairBusyRouteID: null });
  }
}

async function restoreAllGateway() {
  if (getState().sheet?.busy) return;
  const request = beginSheetRequest();
  try {
    const result = await invoke('gateway.restoreAll');
    applyState(result.state);
    const parts = [`Restored Direct mode for ${result.restoredCount} ${result.restoredCount === 1 ? 'server' : 'servers'}.`];
    for (const entry of result.missingEnvironment) {
      parts.push(`“${entry.serverName}” was rebuilt without ${entry.keys.join(', ')} — edit it and enter ${entry.keys.length === 1 ? 'that value' : 'those values'} again.`);
    }
    for (const failure of result.failures) {
      parts.push(`“${failure.serverName}” was not restored: ${failure.message}`);
    }
    const clean = result.failures.length === 0 && result.missingEnvironment.length === 0;
    if (clean) parts.push('Restart the clients to load the original definitions.');
    const notice = { kind: clean ? 'info' : 'warning', message: parts.join(' ') };
    setState({ sheet: null, notice });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    failSheetRequest(request, error);
  }
}

/// Opens the picker with the route's current allow list, or with everything
/// ticked when it has none — the starting point is what the client sees today,
/// so opening the sheet and saving without touching anything changes nothing.
function openToolMask(routeId) {
  const state = getState();
  const route = state.gatewayRoutes.find((entry) => entry.id === routeId);
  if (!route) return;

  const server = state.servers.find((entry) => entry.id === route.serverID);
  const names = (server?.health?.tools ?? []).map((tool) => tool.name);
  setState({
    sheet: {
      kind: 'toolMask',
      routeId,
      selected: route.exposedTools ?? names,
      busy: false,
      error: null,
    },
  });
}

async function saveToolMask(routeId) {
  const sheet = getState().sheet;
  const route = getState().gatewayRoutes.find((entry) => entry.id === routeId);
  const server = getState().servers.find((entry) => entry.id === route?.serverID);
  const names = (server?.health?.tools ?? []).map((tool) => tool.name);

  // Keeping everything is not the same instruction as a list that happens to
  // contain everything: it puts the route back to forwarding bytes untouched
  // (§3.3), rather than leaving a filter in place that currently blocks nothing.
  const keepsEverything = names.length > 0 && names.every((name) => sheet.selected.includes(name));
  const toolNames = keepsEverything ? null : sheet.selected;
  // Counted against the tools the server offers now. The saved list can still
  // name a tool the server has since dropped, and subtracting those produced
  // "hiding -1 of 2".
  const hidden = toolNames === null ? 0 : names.filter((name) => !toolNames.includes(name)).length;

  if (sheet.busy) return;
  const request = beginSheetRequest();
  try {
    applyState(await invoke('gateway.setExposedTools', { routeID: routeId, toolNames }));
    setState({
      sheet: null,
      notice: {
        kind: 'info',
        message:
          hidden === 0
            ? `“${route.serverName}” now offers all of its tools again. Restart the client to apply it.`
            : `Hiding ${hidden} of ${names.length} tools from “${route.serverName}”. Restart the client to apply it.`,
      },
    });
  } catch (error) {
    failSheetRequest(request, error);
  }
}

// MARK: - Tool switches in a client's own file (§7.11)

/// Opens the picker with what the client keeps today, so saving without
/// touching anything writes nothing.
function openToolSwitch(serverId, clientId) {
  const server = getState().servers.find((entry) => entry.id === serverId);
  if (!server) return;
  const off = new Set(server.toolsOff?.[clientId] ?? []);
  const names = (server.health?.tools ?? []).map((tool) => tool.name);
  setState({
    sheet: {
      kind: 'toolSwitch',
      serverId,
      clientId,
      selected: names.filter((name) => !off.has(name)),
      busy: false,
      error: null,
    },
  });
}

async function saveToolSwitch(serverId, clientId) {
  const sheet = getState().sheet;
  if (sheet.busy) return;
  const server = getState().servers.find((entry) => entry.id === serverId);
  const tools = server?.health?.tools ?? [];
  const previous = server?.toolsOff?.[clientId] ?? [];
  const disabledTools = tools.map((tool) => tool.name).filter((name) => !sheet.selected.includes(name));
  const request = beginSheetRequest();
  try {
    const result = await invoke('servers.setDisabledTools', { serverID: serverId, clientID: clientId, disabledTools });
    applyState(result.state);
    const notice = toolSwitchNotice(serverId, result, tools, previous);
    setState({ sheet: null, notice });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    failSheetRequest(request, error);
  }
}

function toolSwitchNotice(serverId, result, tools, previous, { undoing = false } = {}) {
  const clientName = getState().clients.find((entry) => entry.id === result.clientID)?.displayName ?? result.clientID;
  if (!result.requiresRestart) {
    return { kind: 'info', message: `Nothing changed for “${result.serverName}” in ${clientName}.` };
  }
  const off = new Set(result.disabledTools);
  const saved = tools
    .filter((tool) => off.has(tool.name) && tool.tokenCount != null)
    .reduce((total, tool) => total + tool.tokenCount, 0);
  const what = off.size === 0
    ? `All tools of “${result.serverName}” are on in ${clientName} again.`
    : `${off.size} of ${tools.length} tools of “${result.serverName}” are off in ${clientName}${saved > 0 ? `, about ${formatTokens(saved)} tokens less context` : ''}.`;
  return {
    kind: 'info',
    message: `${undoing ? 'Undid the change. ' : ''}${what}${result.backupID ? ' A backup was created first.' : ''} Restart ${clientName} to apply it.`,
    action: undoing
      ? undefined
      : {
          label: 'Undo',
          action: 'undo-tool-switch',
          serverId,
          clientId: result.clientID,
          disabledTools: JSON.stringify(previous),
        },
  };
}

async function undoToolSwitch(serverId, clientId, disabledTools) {
  const server = getState().servers.find((entry) => entry.id === serverId);
  try {
    const result = await invoke('servers.setDisabledTools', { serverID: serverId, clientID: clientId, disabledTools });
    applyState(result.state);
    const notice = toolSwitchNotice(serverId, result, server?.health?.tools ?? [], [], { undoing: true });
    setState({ notice });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    if (reportFailure(error)) await refresh();
  }
}

function openProjectCopy(state, serverId, targetId) {
  const sources = projectSources(state, serverId);
  const targets = copyTargets(state);
  if (!sources.length || !targets.length) return;
  const server = state.servers.find((entry) => entry.id === serverId);
  const vacant = targets.find((client) => (server?.enabledIn[client.id] ?? 'absent') === 'absent');
  setState({ sheet: { kind: 'projectCopy', serverId, sourceId: sources[0].clientID,
    targetId: targetId ?? vacant?.id ?? targets[0].id, busy: false, error: null, preview: null } });
}

async function previewProjectCopy() {
  const current = getState().sheet;
  if (current?.kind !== 'projectCopy' || current.busy) return;
  const request = beginSheetRequest({ error: null, preview: null });
  try {
    const preview = await invoke('servers.projectCopyPreview', {
      serverID: current.serverId, sourceClientID: current.sourceId, targetClientID: current.targetId,
    });
    if (sheetStillOpen(request)) updateSheet({ preview, busy: false });
  } catch (error) { failSheetRequest(request, error); }
}

async function applyProjectCopy() {
  const current = getState().sheet;
  if (current?.kind !== 'projectCopy' || current.busy || !current.preview?.token) return;
  const request = beginSheetRequest();
  try {
    const result = await invoke('servers.applyProjectCopy', { token: current.preview.token });
    applyState(result.state);
    const notice = { kind: 'info', message: `Imported “${result.serverName}” into ${current.preview.targetFile}.`,
      undo: { previousState: 'absent', serverId: current.serverId, clientId: current.targetId } };
    if (sheetStillOpen(request)) setState({ sheet: null });
    setState({ notice });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) { failSheetRequest(request, error, { preview: null, error: error.message }); }
}

// MARK: - Drift

async function openUnifyPreview(serverId, sourceClientId) {
  try {
    const preview = await invoke('servers.unifyPreview', {
      serverID: serverId,
      sourceClientID: sourceClientId,
    });
    setState({ sheet: { kind: 'unifyPreview', preview, busy: false, error: null } });
  } catch (error) {
    reportFailure(error);
  }
}

async function confirmUnify(serverId, sourceClientId) {
  if (getState().sheet?.busy) return;
  const request = beginSheetRequest();
  try {
    const result = await invoke('servers.unify', {
      serverID: serverId,
      sourceClientID: sourceClientId,
    });
    applyState(result.state);

    // Three outcomes worth telling apart: files rewritten, an off copy brought
    // into line without touching any file, and an off copy that could not be.
    const written = result.changed.length;
    const parked = result.parkedUpdated.length;
    const parts = [];
    if (written > 0) {
      parts.push(`${written} client${written === 1 ? '' : 's'} rewritten`);
    }
    if (parked > 0) {
      parts.push(`${parked} switched-off cop${parked === 1 ? 'y' : 'ies'} updated in place`);
    }
    const notice = {
      kind: result.parkedFailures.length > 0 ? 'warning' : 'info',
      message: result.parkedFailures.length > 0
        ? `“${result.serverName}” was unified — ${parts.join(', ')} — but Kytto could not update the stored off copy for ${clientNames(getState(), result.parkedFailures)}. Switching it on there would bring back the old definition.`
        : parts.length === 0
          ? `“${result.serverName}” now reads the same everywhere. Every file was backed up first.`
          : `“${result.serverName}” now reads the same everywhere: ${parts.join(', ')}. Every file was backed up first.`,
    };
    setState({ sheet: null, notice });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    failSheetRequest(request, error);
  }
}

// MARK: - MCP Doctor

async function previewDoctorFix(serverId, fixAction = 'pinResolvedCommand') {
  try {
    const preview = await invoke('doctor.previewFix', { serverID: serverId, action: fixAction });
    setState({ sheet: { kind: 'doctorFix', serverId, preview, busy: false, error: null } });
  } catch (error) {
    reportFailure(error);
  }
}

async function applyDoctorFix(serverId) {
  // The version travels back so the native side writes only the release this
  // preview showed, not whatever a later lookup found.
  const { preview, busy } = getState().sheet;
  if (busy) return;
  const request = beginSheetRequest();
  try {
    const result = await invoke('doctor.applyFix', {
      serverID: serverId,
      action: preview.action ?? 'pinResolvedCommand',
      version: preview.version ?? null,
    });
    applyState(result.state);
    const notice = doctorFixNotice(preview, result);
    setState({ sheet: null, notice });
    await refreshAfterMutation(['Backups', 'Profiles'], notice);
  } catch (error) {
    failSheetRequest(request, error);
  }
}

/**
 * What a repair did, in words. A package pin that could not reach a switched-off
 * copy Kytto is holding is a warning: switching that copy on would bring the
 * unpinned version back.
 */
function doctorFixNotice(preview, result) {
  if (preview.action !== 'pinPackageVersion') {
    return { kind: 'info', message: `Pinned the verified executable for “${result.serverName}”. Affected configurations were backed up first.` };
  }
  const parkedFailures = result.parkedFailures ?? [];
  if (parkedFailures.length > 0) {
    const names = clientNames(getState(), parkedFailures);
    return {
      kind: 'warning',
      message: `Pinned ${preview.packageName} to ${preview.version} for “${result.serverName}”, but Kytto could not update the switched-off copy it holds for ${names}. Switching it on there would bring back the unpinned version.`,
    };
  }
  return { kind: 'info', message: `Pinned ${preview.packageName} to ${preview.version} for “${result.serverName}”. Affected configurations were backed up first.` };
}

// A sheet's request can outlive the sheet: a configs.changed push can rebuild
// the world under it. Each busy request carries a token, so a failure lands on
// the sheet that started it — or, when that sheet is gone, as a notice instead
// of resurrecting a sheet with no kind that swallows the error.
let sheetRequestSerial = 0;

/** Marks the open sheet busy and returns the token naming this request. */
function beginSheetRequest(changes = { error: null }) {
  const request = ++sheetRequestSerial;
  setState({ sheet: { ...getState().sheet, ...changes, busy: true, request } });
  return request;
}

/** True while the sheet on screen is still the one that started `request`. */
const sheetStillOpen = (request) => getState().sheet?.request === request;

/** Puts a failure back on the sheet that asked, or reports it if it is gone. */
function failSheetRequest(request, error, changes = { error: error.message }) {
  if (sheetStillOpen(request)) {
    setState({ sheet: { ...getState().sheet, ...changes, busy: false } });
  } else {
    reportFailure(error);
  }
}

/** For confirmations that close on failure and say why in a notice. */
function closeSheetAfterFailure(request, error) {
  const changedOnDisk = reportFailure(error);
  if (sheetStillOpen(request)) setState({ sheet: null });
  return changedOnDisk;
}

/**
 * Whether a write was refused because the config changed underneath Kytto.
 * Decided by the error's code. The wording is only a fallback for a shell that does
 * not send the code yet, so rephrasing the message cannot turn this recoverable case
 * into a plain error.
 */
function isChangedOnDisk(error) {
  return error?.code === 'changedOnDisk' || /changed on disk/i.test(error?.message ?? '');
}

/**
 * Turns a write failure into something the user can act on.
 * @param {{ label: string, action: string }} [retry] what the notice offers when the
 *   file changed on disk; by default, a refresh.
 */
function reportFailure(error, retry = null) {
  const changedOnDisk = isChangedOnDisk(error);
  setState({
    notice: {
      kind: changedOnDisk ? 'warning' : 'error',
      message: changedOnDisk
        ? `${error.message} Kytto did not write anything.${retry ? ' The current version is loaded now.' : ' Refresh to load the current version, then try again.'}`
        : error.message,
      ...(changedOnDisk ? { action: retry ?? { label: 'Refresh', action: 'refresh-after-conflict' } } : {}),
    },
  });
  return changedOnDisk;
}

// MARK: - Toggling

async function toggleCell(
  serverId,
  clientId,
  previousState,
  { closeSheetOnSuccess = false, failureInSheet = false } = {},
) {
  // Read before the write: afterwards the definition is in the client and the
  // state cannot say whether this click is the one that put it there.
  const before = getState().servers.find((entry) => entry.id === serverId);
  const wasAbsent = previousState === 'absent';
  const enabled = previousState !== 'enabled';
  const arrivingByRelativePath = wasAbsent && enabled && before?.hasRelativePath;

  setCellBusy(serverId, clientId, true);
  try {
    const result = await invoke('servers.setEnabled', {
      serverID: serverId,
      clientID: clientId,
      enabled,
    });
    // Capture the reversal before replacing the discovery state. In particular,
    // an absent cell is no longer absent in the reply and only the returned
    // backup can restore the exact pre-write bytes.
    const undo = {
      previousState,
      clientId,
      serverId,
      backupId: result.backupID ?? null,
    };
    applyState(result.state);

    const client = getState().clients.find((entry) => entry.id === result.clientID);
    const clientName = client?.displayName ?? result.clientID;
    let notice;

    // Removing a definition to switch a server off is surprising enough that it
    // gets said out loud, along with the fact that it is reversible.
    if (result.wasParked) {
      notice = {
        kind: 'info',
        message: `${clientName} has no "disabled" state, so “${result.serverName}” was removed from ${result.pathDisplay} and stored by Kytto. Switching it back on restores it exactly.`,
        undo,
      };
    } else if (arrivingByRelativePath) {
      // The write succeeded, which is the whole problem: nothing else on screen
      // will ever say that this one may not run. A health check is the only
      // thing that settles it, so the notice points at one.
      notice = {
        kind: 'warning',
        message: `“${result.serverName}” was added to ${clientName}, but it is launched through a relative path. That path is resolved against the directory the client runs from, so it may not start here — check it before relying on it.`,
        undo,
      };
    } else {
      const outcome = previousState === 'absent'
        ? `Added “${result.serverName}” to ${clientName}.`
        : `${result.enabled ? 'Turned on' : 'Turned off'} “${result.serverName}” in ${clientName}.`;
      notice = { kind: 'info', message: outcome, undo };
    }
    setState({ sheet: closeSheetOnSuccess ? null : getState().sheet, notice });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    if (failureInSheet && getState().sheet?.kind === 'confirmMatrixWrite') {
      const changedOnDisk = isChangedOnDisk(error);
      setState({
        sheet: {
          ...getState().sheet,
          busy: false,
          error: changedOnDisk
            ? `${error.message} Kytto did not write anything. Refresh, then try again.`
            : error.message,
        },
      });
      if (changedOnDisk) await refresh();
    } else if (reportFailure(error, {
      // The file changed underneath: load what is there now, and offer the same
      // switch again against it rather than leaving the user to find the cell.
      label: 'Try again',
      action: 'retry-toggle',
      serverId,
      clientId,
      enable: String(enabled),
    })) {
      await refresh();
    }
  } finally {
    setCellBusy(serverId, clientId, false);
  }
}

/// Repeats a switch that was refused because the config changed on disk. The re-read
/// may have made it unnecessary — the other edit could be this one.
async function retryToggle(serverId, clientId, enable) {
  const state = getState();
  const server = state.servers.find((entry) => entry.id === serverId);
  if (!server) {
    setState({ notice: { kind: 'warning', message: 'That server is no longer in any configuration, so there is nothing to switch.' } });
    return;
  }
  const current = server.enabledIn[clientId] ?? 'absent';
  if ((current === 'enabled') === enable) {
    const client = state.clients.find((entry) => entry.id === clientId)?.displayName ?? clientId;
    setState({ notice: { kind: 'info', message: `“${server.name}” is already ${enable ? 'on' : 'off'} in ${client}, so nothing was changed.` } });
    return;
  }
  setState({ notice: null });
  await toggleCell(serverId, clientId, current);
}

async function confirmMatrixWrite() {
  const current = getState().sheet;
  if (current?.kind !== 'confirmMatrixWrite' || current.busy) return;

  const request = beginSheetRequest();
  try {
    const settings = await invoke('settings.confirmMatrixWrites');
    setState({ settings });
  } catch (error) {
    failSheetRequest(request, error);
    return;
  }

  await toggleCell(current.serverId, current.clientId, current.previousState, {
    closeSheetOnSuccess: true,
    failureInSheet: true,
  });
}

/// Quits and reopens the chosen clients (issue #14). The sheet stays busy until the native
/// side has answered, then closes and reports what happened.
async function confirmRestart() {
  const current = getState().sheet;
  if (current?.kind !== 'confirmRestart' || current.busy) return;

  const request = beginSheetRequest();
  try {
    const result = await invoke('restarts.restart', { clientIDs: current.clientIDs });
    applyState(result.state);
    setState({ sheet: null, notice: restartNotice(result) });
    await verifyAfterRestart(result);
  } catch (error) {
    failSheetRequest(request, error);
  }
}

/**
 * A restart only proves the app came back. Whether the definition it loaded actually
 * starts is a separate question, and the client answers it somewhere the user is not
 * looking — so Kytto checks the servers that changed and says so in the same notice.
 * Kytto starts them itself; it cannot see inside the client.
 */
async function verifyAfterRestart(result) {
  const serverIds = [...new Set((result.verify ?? []).flatMap((entry) => entry.serverIDs))];
  if (serverIds.length === 0 || getState().healthProgress) return;
  const base = restartNotice(result);
  const failed = [];
  const waiting = [];
  let checked = 0;
  for (const serverId of serverIds) {
    if (getState().checking.has(serverId)) continue;
    setChecking(serverId, true);
    try {
      const reply = await invoke('health.check', { serverID: serverId });
      applyState(reply.state);
      checked += 1;
      const name = getState().servers.find((entry) => entry.id === serverId)?.name ?? serverId;
      if (reply.health.status === 'failed') failed.push({ serverId, name });
      else if (reply.health.status === 'needsAuthorization') waiting.push(name);
    } catch {
      // A check that could not run says nothing about the server either way.
    } finally {
      setChecking(serverId, false);
    }
  }
  if (checked === 0) return;

  const quoted = (names) => names.map((name) => `“${name}”`).join(', ');
  const parts = [base.message];
  const passed = checked - failed.length - waiting.length;
  if (failed.length === 0) {
    if (passed > 0) {
      parts.push(`Kytto checked the ${passed === 1 ? 'server that changed, and it starts' : `${passed} servers that changed, and they start`}.`);
    }
  } else {
    parts.push(`${quoted(failed.map((entry) => entry.name))} did not start when Kytto checked ${failed.length === 1 ? 'it' : 'them'} after the restart, so the client is probably showing ${failed.length === 1 ? 'it' : 'them'} as failed.`);
  }
  if (waiting.length > 0) parts.push(`${quoted(waiting)} ${waiting.length === 1 ? 'is' : 'are'} waiting for a sign-in.`);
  setState({
    notice: {
      kind: failed.length > 0 ? 'warning' : base.kind,
      message: parts.join(' '),
      ...(failed.length > 0
        ? { action: { label: failed.length === 1 ? 'Open server' : `Open “${failed[0].name}”`, action: 'open-server', serverId: failed[0].serverId } }
        : {}),
    },
  });
}

/// One line per outcome. Any client that did not restart makes it an error, and its
/// notice stays (issue #14).
function restartNotice(result) {
  const failures = result.failures ?? [];
  if (failures.length > 0) {
    return {
      kind: 'error',
      message: failures
        .map((failure) => `${clientNames(getState(), [failure.clientID])}: ${failure.message}`)
        .join(' '),
    };
  }
  const messages = [];
  if (result.restarted.length > 0) {
    messages.push(`Restarted ${clientNames(getState(), result.restarted)}.`);
  }
  if (result.notRunning.length > 0) {
    messages.push(`${clientNames(getState(), result.notRunning)} was not running and will read the new configuration when opened.`);
  }
  return { kind: 'info', message: messages.join(' ') };
}

/// The page asks for settings; what a settings window is stays native (§3.2).
async function openSettings() {
  try {
    await invoke('settings.open');
  } catch (error) {
    reportFailure(error);
  }
}

async function setShowsCustomSources() {
  const shown = getState().settings?.showsCustomSources === false;
  try {
    const settings = await invoke('settings.setShowsCustomSources', { shown });
    setState({ settings });
  } catch (error) {
    reportFailure(error);
  }
}

async function undoMatrixWrite() {
  const current = getState().notice;
  const undo = current?.undo;
  if (!undo || current.undoBusy) return;

  setState({ notice: { ...current, undoBusy: true } });
  try {
    const plan = matrixUndoPlan(undo);
    const name = getState().servers.find((server) => server.id === undo.serverId)?.name ?? undo.serverId;
    const result = await invoke(plan.command, plan.payload);
    applyState(result.state ?? result);
    const notice = {
      kind: 'info',
      message: undo.previousState === 'absent'
        ? `Undone: “${name}” was removed from that client again.`
        : 'Undone. The previous client state is restored.',
    };
    setState({ notice });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    const changedOnDisk = isChangedOnDisk(error);
    setState({
      notice: {
        ...current,
        kind: changedOnDisk ? 'warning' : 'error',
        message: changedOnDisk
          ? `${error.message} Refresh to load the current file, then try Undo again.`
          : `Undo failed: ${error.message}`,
        undoBusy: false,
      },
    });
  }
}

// MARK: - Authoring

function openForm(changes) {
  setState({
    sheet: {
      kind: 'form',
      mode: 'create',
      step: 'pick',
      draft: emptyDraft(),
      targets: [],
      errors: [],
      envHints: {},
      note: null,
      busy: false,
      ...changes,
    },
  });
}

function updateSheet(changes) {
  setState({ sheet: { ...getState().sheet, ...changes } });
}

function updateDraft(changes) {
  const sheet = getState().sheet;
  updateSheet({ draft: { ...sheet.draft, ...changes }, errors: [] });
}

function pickFromCatalog(catalogId) {
  const entry = getState().catalog.find((item) => item.id === catalogId);
  if (!entry) return;

  const placeholders = entry.placeholders ?? [];
  updateSheet({
    step: 'form',
    draft: {
      name: entry.name,
      transport: entry.transport,
      command: entry.command ?? '',
      args: [...(entry.args ?? [])],
      env: (entry.env ?? []).map((item) => ({ key: item.key, value: '' })),
      url: entry.url ?? '',
    },
    envHints: Object.fromEntries((entry.env ?? []).map((item) => [item.key, item.hint])),
    note: placeholders.length
      ? `Replace ${placeholders.map((item) => `${item.token} (${item.label}, e.g. ${item.example})`).join(' and ')} below.`
      : entry.requires
        ? `Needs ${entry.requires} installed.`
        : null,
  });
}

async function submitForm() {
  const sheet = getState().sheet;
  if (sheet.busy) return;
  const request = beginSheetRequest({ errors: [] });

  // Empty values mean "unchanged" when editing, and nothing at all when
  // creating. Either way an empty string would overwrite a real secret.
  const env = sheet.draft.env
    .filter((entry) => entry.key.trim() !== '')
    .map((entry) => ({
      key: entry.key,
      value: entry.value === '' || entry.value === null ? null : entry.value,
      previousKey: entry.originalKey && entry.originalKey !== entry.key ? entry.originalKey : null,
    }));
  const draft = { ...sheet.draft, env };

  try {
    const result =
      sheet.mode === 'edit'
        ? await invoke('servers.update', { serverID: sheet.serverId, draft })
        : await invoke('servers.create', { draft, clientIDs: sheet.targets });

    applyState(result.state);
    const notice = {
      kind: 'info',
      message:
        sheet.mode === 'edit'
          ? `Saved “${result.serverName}”.`
          : `Added “${result.serverName}” to ${result.changed.length} client${result.changed.length === 1 ? '' : 's'}.`,
    };
    setState({
      sheet: null,
      notice,
    });
    await refreshAfterMutation(['Backups', 'Profiles'], notice);
  } catch (error) {
    // Validation failures belong in the form, next to the fields they describe.
    failSheetRequest(request, error, { errors: [error.message] });
  }
}

async function confirmDelete(serverId) {
  // Busy until the reply lands: a second click would ask native to delete a
  // server that is already gone and report "No such server".
  if (getState().sheet?.busy) return;
  const request = beginSheetRequest({});
  try {
    const result = await invoke('servers.delete', { serverID: serverId });
    applyState(result.state);
    const notice = { kind: 'info', message: `Deleted “${result.serverName}”. The files it was in were backed up first.` };
    setState({ sheet: null, notice });
    await refreshAfterMutation(['Backups', 'Profiles'], notice);
  } catch (error) {
    closeSheetAfterFailure(request, error);
  }
}

async function confirmRemoveFromClient(serverId, clientId) {
  // The client's name is read before the reply lands, because a removal that
  // empties the last row takes the client's own entry out of the state with it.
  const clientName =
    getState().clients.find((entry) => entry.id === clientId)?.displayName ?? clientId;
  if (getState().sheet?.busy) return;
  const request = beginSheetRequest({});
  try {
    const result = await invoke('servers.removeFromClient', {
      serverID: serverId,
      clientID: clientId,
    });
    applyState(result.state);
    const notice = {
      kind: 'info',
      message: `Took “${result.serverName}” out of ${clientName}. The file was backed up first, so this can be undone from Backups.`,
    };
    setState({
      sheet: null,
      notice,
    });
    await refreshAfterMutation(['Backups', 'Profiles'], notice);
  } catch (error) {
    closeSheetAfterFailure(request, error);
  }
}

// MARK: - Secrets

async function reloadSecrets() {
  setState({ secrets: await invoke('secrets.list') });
}

async function revealSecret(secretId) {
  // §6: never rendered by default, only behind an explicit action.
  if (!window.confirm('Show this value in plain text on screen?')) return;
  try {
    const { value } = await invoke('secrets.reveal', { secretID: secretId });
    setState({ revealedSecrets: { ...getState().revealedSecrets, [secretId]: value } });
  } catch (error) {
    reportFailure(error);
  }
}

function hideSecret(secretId) {
  const next = { ...getState().revealedSecrets };
  delete next[secretId];
  setState({ revealedSecrets: next });
}

async function confirmRotate(secretId) {
  const sheet = getState().sheet;
  if (!sheet.value) {
    setState({ sheet: { ...sheet, error: 'Enter the new value.' } });
    return;
  }
  if (sheet.busy) return;
  const request = beginSheetRequest();
  try {
    const result = await invoke('secrets.rotate', {
      secretID: secretId,
      newValue: sheet.value,
      storeInSecretStore: sheet.storeInSecretStore !== false,
    });
    applyState(result.state);
    const notice = {
      kind: 'info',
      message: `${result.key} updated in ${result.updatedCount} place${result.updatedCount === 1 ? '' : 's'}. Restart the affected clients to pick it up.`,
    };
    setState({
      sheet: null,
      revealedSecrets: {},
      notice,
    });
    await refreshAfterMutation(['Secrets', 'Backups'], notice);
  } catch (error) {
    failSheetRequest(request, error);
  }
}

// MARK: - Health

function setChecking(serverId, busy) {
  const next = new Set(getState().checking);
  if (busy) next.add(serverId);
  else next.delete(serverId);
  setState({ checking: next });
}

/// Contract alerts present now, keyed so a fresh change to a server that was
/// already flagged counts as new too.
const contractAlertKeys = () =>
  new Set((getState().contractAlerts ?? []).map((alert) => `${alert.serverID}@${alert.changedAt}`));

/// Alerts the last reply raised that were not on screen before it.
function newContractAlerts(before) {
  return (getState().contractAlerts ?? []).filter(
    (alert) => !before.has(`${alert.serverID}@${alert.changedAt}`),
  );
}

/// A passing check used to clear the notice, so a check that *raised* a contract
/// alert was announced only by a small badge on the row.
function contractNotice(alerts) {
  if (alerts.length === 0) return null;
  if (alerts.length === 1) {
    return {
      kind: 'warning',
      message: `“${alerts[0].serverName}” changed what it tells the model — review it in the server’s details.`,
    };
  }
  return {
    kind: 'warning',
    message: `${alerts.length} servers changed what they tell the model — review each in its server’s details.`,
  };
}

async function checkServer(serverId) {
  // "Check all" already covers this server, and two runs racing would each
  // write the notice — a passing single check erased the run's contract report.
  if (getState().checking.has(serverId) || getState().healthProgress) return;
  setChecking(serverId, true);
  const alertsBefore = contractAlertKeys();
  try {
    const result = await invoke('health.check', { serverID: serverId });
    applyState(result.state);
    let notice;
    if (result.health.status === 'failed') {
      notice = { kind: 'warning', message: `${firstLine(result.health.message ?? 'Check failed.')} Open the server for the full output.` };
    } else if (result.health.status === 'needsAuthorization') {
      notice = {
        kind: 'info',
        message: `${firstLine(result.health.message ?? 'Waiting for authorization.')} Open the server for the sign-in link.`,
      };
    } else {
      notice = contractNotice(
        newContractAlerts(alertsBefore).filter((alert) => alert.serverID === serverId),
      );
    }
    setState({ notice });
    await refreshAfterMutation(['Profiles'], notice);
  } catch (error) {
    reportFailure(error);
  } finally {
    setChecking(serverId, false);
  }
}

// MARK: - Remote sign-in (§7.3)
//
// Only an opaque server id crosses. Discovery, the consent and client-ID prompts, the
// browser, the loopback callback and every token are native; what comes back is the
// ordinary state, and the next check shows what the new authorization does.

async function signInRemote(serverId) {
  // The same busy flag as a check: a sign-in, a check and a check-all never overlap.
  if (getState().checking.has(serverId) || getState().healthProgress) return;
  setChecking(serverId, true);
  try {
    applyState(await invoke('health.signInRemote', { serverID: serverId }));
    const server = getState().servers.find((entry) => entry.id === serverId);
    setState({
      notice: server?.health?.status === 'passed'
        ? { kind: 'info', message: `Signed in. Kytto checked “${server.name}” with its saved authorization.` }
        : { kind: 'info', message: 'The sign-in dialog closed. The server’s details show the latest check.' },
    });
  } catch (error) {
    reportFailure(error);
  } finally {
    setChecking(serverId, false);
  }
}

async function forgetRemoteAuthorization(serverId) {
  try {
    await invoke('health.forgetRemoteAuthorization', { serverID: serverId });
    setState({
      notice: {
        kind: 'info',
        message: 'Kytto’s saved sign-in was removed from the credential store. Your clients’ own sign-ins are untouched.',
      },
    });
  } catch (error) {
    reportFailure(error);
  }
}

async function openAuthorization(serverId) {
  try {
    await invoke('health.openAuthorization', { serverID: serverId });
    setState({
      notice: {
        kind: 'info',
        message: 'Opened the sign-in page in your browser. Complete the authorization there, then check the server again.',
      },
    });
  } catch (error) {
    reportFailure(error);
  }
}

async function checkAll() {
  // The Doctor and the matrix toolbar both offer this; one run at a time.
  if (getState().healthProgress) return;
  const alertsBefore = contractAlertKeys();
  setState({ healthProgress: { serverName: '', index: 0, total: 0 }, notice: null });
  try {
    applyState(await invoke('health.checkAll'));
    const notice = contractNotice(newContractAlerts(alertsBefore));
    setState({ notice });
    await refreshAfterMutation(['Profiles'], notice);
  } catch (error) {
    reportFailure(error);
  } finally {
    setState({ healthProgress: null });
  }
}

/// "Check visible" (§7.1.1): the servers the filters leave, one after another,
/// each through the same `health.check` a single "Check now" uses. The list is
/// taken once, up front — a refresh or a keystroke in the filter while it runs
/// must not change which servers this run promised to check — and the batch
/// stops looking at anything that is not on it.
async function checkVisible() {
  if (getState().healthProgress || getState().checking.size > 0) return;
  const visible = visibleServers();
  // Like Check all, a batch never starts a server only a repository file names
  // (roadmap §12); its own Check now still does.
  const servers = visible
    .filter((server) => !isRepositoryOnly(server))
    .map((server) => ({ id: server.id, name: server.name }));
  const repositoryOnly = visible.length - servers.length;
  const leftOut = repositoryOnly === 0
    ? null
    : `${repositoryOnly} found only in a repository file ${repositoryOnly === 1 ? 'was' : 'were'} left out; check ${repositoryOnly === 1 ? 'it' : 'them'} from ${repositoryOnly === 1 ? 'its' : 'their'} own page.`;
  if (servers.length === 0) {
    if (leftOut) setState({ notice: { kind: 'info', message: `Nothing was checked. ${leftOut}` } });
    return;
  }

  const alertsBefore = contractAlertKeys();
  const failed = [];
  const incomplete = [];
  const waiting = [];
  setState({ healthProgress: { serverName: '', index: 0, total: servers.length }, notice: null });
  try {
    for (const [index, server] of servers.entries()) {
      setState({ healthProgress: { serverName: server.name, index: index + 1, total: servers.length } });
      setChecking(server.id, true);
      try {
        let result;
        try {
          result = await invoke('health.check', { serverID: server.id });
        } catch {
          incomplete.push(server.name);
          continue;
        }
        applyState(result.state);
        if (result.health.status === 'failed') failed.push(server.name);
        if (result.health.status === 'needsAuthorization') waiting.push(server.name);
      } finally {
        setChecking(server.id, false);
      }
    }
    const checked = servers.length - incomplete.length;
    const messages = [`Checked ${checked} visible server${checked === 1 ? '' : 's'}.`];
    if (incomplete.length) messages.push(`Could not complete the check for ${incomplete.join(', ')}.`);
    if (leftOut) messages.push(leftOut);
    if (failed.length > 0) messages.push(`Failed health checks: ${failed.join(', ')}.`);
    if (waiting.length > 0) messages.push(`${waiting.length} ${waiting.length === 1 ? 'requires' : 'require'} sign-in.`);
    const contract = contractNotice(newContractAlerts(alertsBefore));
    if (contract) messages.push(contract.message);
    const notice = {
      kind: incomplete.length > 0 || failed.length > 0 || waiting.length > 0 || contract ? 'warning' : 'info',
      message: messages.join(' '),
    };
    setState({ notice });
    await refreshAfterMutation(['Profiles'], notice);
  } catch (error) {
    reportFailure(error);
  } finally {
    setState({ healthProgress: null });
  }
}

/// Asks osv.dev (and, for npm, the registry) about one server's package —
/// only on this click (§7.10). The findings land in Doctor; the notice says
/// the verdict in one line.
async function checkPackageSafety(serverId) {
  if (getState().packageSafetyBusyServerID) return;
  setState({ packageSafetyBusyServerID: serverId, notice: null });
  try {
    applyState(await invoke('doctor.checkPackageSafety', { serverID: serverId }));
    const server = getState().servers.find((entry) => entry.id === serverId);
    const safety = server?.packageSafety;
    let message = `Checked ${safety?.packageName ?? server?.name ?? 'the package'}: no known malware`;
    if (safety?.malware) {
      message = `${safety.packageName} is listed as malware (${safety.advisoryIDs.filter((id) => id.startsWith('MAL-')).join(', ')}). Switch it off and see MCP Doctor.`;
    } else {
      if (safety?.advisoryIDs.length) message += `, ${safety.advisoryIDs.length} known vulnerabilit${safety.advisoryIDs.length === 1 ? 'y' : 'ies'}`;
      if (safety?.installScripts.length) message += `, runs ${safety.installScripts.join(' and ')} on install`;
      message += '. Details are in MCP Doctor.';
    }
    // A finding about the package, not a failure of Kytto: warning, never the
    // error banner that offers to report a bug.
    setState({ notice: { kind: safety?.malware || safety?.advisoryIDs.length || safety?.installScripts.length ? 'warning' : 'info', message } });
  } catch (error) {
    reportFailure(error);
  } finally {
    setState({ packageSafetyBusyServerID: null });
  }
}

const firstLine = (text) => String(text).split('\n')[0];

async function restoreBackup(backupId, clientId) {
  // One revert at a time: a double click wrote the same backup twice, and two
  // different reverts racing on one client leave whichever lands last.
  if (getState().restoringBackupId) return;
  setState({ restoringBackupId: backupId });
  try {
    applyState(await invoke('backups.restore', { backupID: backupId, clientID: clientId }));
    const notice = { kind: 'info', message: 'Reverted. The version it replaced was backed up too.' };
    setState({ notice });
    await refreshAfterMutation(['Backups'], notice);
  } catch (error) {
    reportFailure(error);
  } finally {
    setState({ restoringBackupId: null });
  }
}

// MARK: - Event routing

// One listener per event type on the container. Not one per row, and never a
// listener attached inside a render.
root.addEventListener('click', async (event) => {
  const target = event.target.closest('[data-action]');
  if (!target) return;

  const state = getState();
  const sheet = state.sheet;

  try {
    switch (target.dataset.action) {
    case 'refresh':
      if (state.phase === 'error') await load();
      else await refresh();
      break;
    case 'check-for-updates':
      await checkForUpdates(true);
      break;
    case 'download-update':
      await downloadUpdate();
      break;
    case 'cancel-update':
      try {
        await invoke('updates.cancel');
        setState({ updateProgress: null });
      } catch (error) {
        setState({ notice: { kind: 'error', message: error.message } });
      }
      break;
    case 'open-update-download':
      try {
        await invoke('updates.openDownload');
      } catch (error) {
        setState({ notice: { kind: 'error', message: error.message } });
      }
      break;
    case 'install-update':
      await installUpdate();
      break;
    case 'dismiss-update':
      setState({ updateDismissed: true });
      break;
    case 'open-agent-import':
      openAgentImport();
      break;
    case 'agent-import-prompt':
      await loadAgentImportPrompt();
      break;
    case 'agent-import-preview':
      await previewAgentImport();
      break;
    case 'agent-import-submit':
      await submitAgentImport();
      break;
    case 'open-library':
      openLibrary();
      break;
    case 'library-choose-directory':
      await chooseLibraryDirectory();
      break;
    case 'library-scan':
      await scanLibrary();
      break;
    case 'library-select-candidate':
      selectLibraryCandidate(target.dataset.candidateId);
      break;
    case 'library-preview':
      await previewLibrary();
      break;
    case 'library-submit':
      await submitLibrary();
      break;
    case 'open-skills':
      openSkills();
      break;
    case 'skills-choose-directory':
      await chooseSkillsDirectory();
      break;
    case 'skills-scan':
      await inventorySkills(getState().sheet?.sessionID ?? null);
      break;
    case 'check-provenance':
      await checkLatestProvenance(target.dataset.serverId);
      break;
    case 'check-package-safety':
      await checkPackageSafety(target.dataset.serverId);
      break;
    case 'toggle': {
      const client = state.clients.find((entry) => entry.id === target.dataset.clientId);
      if (target.disabled || target.classList.contains('busy') || client?.isReadOnly || client?.state === 'notInstalled') break;
      const previousState = target.dataset.state ?? (target.dataset.enabled === 'true' ? 'enabled' : 'disabled');
      const hasProjectSource = previousState === 'absent' && projectSources(state, target.dataset.serverId).length > 0;
      if (hasProjectSource && state.definitions[target.dataset.serverId].copies[0]?.repository) {
        openProjectCopy(state, target.dataset.serverId, client.id);
        break;
      }
      if (hasProjectSource || needsMatrixWriteConfirmation(state.settings, client)) {
        setState({
          sheet: {
            kind: 'confirmMatrixWrite',
            serverId: target.dataset.serverId,
            clientId: target.dataset.clientId,
            previousState,
            busy: false,
            error: null,
          },
        });
        break;
      }
      await toggleCell(
        target.dataset.serverId,
        target.dataset.clientId,
        previousState,
      );
      break;
    }
    case 'confirm-matrix-write':
      await confirmMatrixWrite();
      break;
    case 'undo-matrix-write':
      await undoMatrixWrite();
      break;
    case 'refresh-after-conflict':
      setState({ notice: null });
      await refresh();
      if (!getState().notice) {
        setState({ notice: { kind: 'info', message: 'Loaded the current configuration. Make your change again.' } });
      }
      break;
    case 'retry-toggle':
      await retryToggle(target.dataset.serverId, target.dataset.clientId, target.dataset.enable === 'true');
      break;
    case 'retry-profile-apply':
      await retryProfileApply(target.dataset.profileId, target.dataset.clientId);
      break;
    case 'revert-profile-apply':
      await revertProfileApply(target.dataset.clientId, target.dataset.changes);
      break;
    case 'toggle-custom-sources':
      await setShowsCustomSources();
      break;
    case 'open-settings':
      await openSettings();
      break;
    // The sidebar names a place rather than toggling one, so picking the screen
    // you are already on is a no-op instead of a way back to the matrix.
    case 'select-panel': {
      const panel = target.dataset.panel ?? null;
      if (panel === state.panel) break;
      if (panel === 'secrets') await reloadSecrets();
      if (panel === 'activity') await reloadActivity();
      setState({ panel, selectedClient: null, revealedSecrets: {} });
      break;
    }
    // A different subject on the same screen when one client follows another, so
    // it is its own action rather than a panel that is never a no-op (§7.8).
    case 'select-client': {
      const clientId = target.dataset.clientId;
      if (state.panel === 'client' && state.selectedClient === clientId) break;
      setState({ panel: 'client', selectedClient: clientId, revealedSecrets: {} });
      break;
    }
    case 'reveal-secret':
      await revealSecret(target.dataset.secretId);
      break;
    case 'hide-secret':
      hideSecret(target.dataset.secretId);
      break;
    case 'rotate-secret':
      setState({
        sheet: { kind: 'rotate', secretId: target.dataset.secretId, value: '', storeInSecretStore: true, busy: false, error: null },
      });
      break;
    case 'confirm-rotate':
      await confirmRotate(target.dataset.secretId);
      break;
    case 'adopt-secret':
      setState({ secrets: await invoke('secrets.adopt', { secretID: target.dataset.secretId }) });
      break;
    case 'forget-secret':
      setState({ secrets: await invoke('secrets.forget', { secretID: target.dataset.secretId }) });
      break;
    case 'restrict-permissions':
      setState({
        secrets: await invoke('secrets.restrictPermissions', { clientID: target.dataset.clientId }),
        notice: { kind: 'info', message: 'That file can now only be read by you.' },
      });
      break;
    case 'restore-backup':
      await restoreBackup(target.dataset.backupId, target.dataset.clientId);
      break;
    case 'acknowledge-restarts':
      applyState(await invoke('restarts.acknowledge', { clientID: null }));
      break;
    case 'restart-client':
      setState({ sheet: { kind: 'confirmRestart', clientIDs: [target.dataset.clientId], busy: false, error: null } });
      break;
    case 'restart-clients': {
      const pending = Object.entries(getState().pendingRestarts ?? {})
        .filter(([, count]) => count > 0)
        .map(([id]) => id);
      const clientIDs = restartableClientIds(getState()).filter((id) => pending.includes(id));
      setState({ sheet: { kind: 'confirmRestart', clientIDs, busy: false, error: null } });
      break;
    }
    case 'confirm-restart':
      await confirmRestart();
      break;
    case 'acknowledge-restart':
      applyState(await invoke('restarts.acknowledge', { clientID: target.dataset.clientId ?? null }));
      break;
    case 'dismiss-restart':
      applyState(await invoke('restarts.dismiss', { clientID: target.dataset.clientId ?? null }));
      break;
    case 'dismiss-restarts':
      applyState(await invoke('restarts.dismiss', { clientID: null }));
      break;
    case 'dismiss-notice':
      setState({ notice: null });
      break;
    case 'finish-onboarding':
      setState({ settings: await invoke('onboarding.complete') });
      break;

    case 'refresh-activity':
      await reloadActivity();
      break;
    case 'copy-activity-report':
      try {
        await invoke('clipboard.writeText', { text: activityReport(state) });
        setState({ notice: { kind: 'info', message: 'Copied a metadata-only gateway support report. Arguments, results and environment values were not captured.' } });
      } catch (error) {
        reportFailure(error);
      }
      break;
    case 'acknowledge-contract':
      if (state.acknowledgingContract) break;
      setState({ acknowledgingContract: target.dataset.serverId });
      try {
        applyState(await invoke('contract.acknowledge', {
          serverID: target.dataset.serverId,
          reviewToken: target.dataset.reviewToken || null,
        }));
        setState({
          notice: {
            kind: 'info',
            message: 'Marked as reviewed. Kytto will report the next change against this contract.',
          },
        });
      } catch (error) {
        reportFailure(error);
      } finally {
        setState({ acknowledgingContract: null });
      }
      break;
    case 'open-project-copy':
      openProjectCopy(state, target.dataset.serverId, target.dataset.clientId);
      break;
    case 'preview-project-copy':
      await previewProjectCopy();
      break;
    case 'apply-project-copy':
      await applyProjectCopy();
      break;
    case 'acknowledge-launch':
      try {
        applyState(await invoke('launch.acknowledge', { token: target.dataset.token }));
      } catch (error) { await refresh(); reportFailure(error); }
      break;
    case 'unify-server':
      await openUnifyPreview(target.dataset.serverId, target.dataset.clientId);
      break;
    case 'confirm-unify':
      await confirmUnify(target.dataset.serverId, target.dataset.clientId);
      break;
    case 'doctor-preview-fix':
      await previewDoctorFix(target.dataset.serverId, target.dataset.fixAction);
      break;
    case 'doctor-apply-fix':
      await applyDoctorFix(target.dataset.serverId);
      break;

    case 'new-profile':
      openProfileEditor();
      break;
    case 'edit-profile': {
      const profile = state.profiles.find((entry) => entry.id === target.dataset.profileId);
      if (profile) openProfileEditor(profile);
      break;
    }
    case 'save-profile':
      await saveProfile();
      break;
    case 'apply-profile': {
      const client = defaultProfileClient(state);
      setState({
        sheet: {
          kind: 'profileApply',
          profileId: target.dataset.profileId,
          clientId: client?.id ?? null,
          busy: false,
        },
      });
      break;
    }
    case 'confirm-profile-apply':
      await applyProfile(target.dataset.profileId, target.dataset.clientId);
      break;
    case 'delete-profile':
      setState({ sheet: { kind: 'profileDelete', profileId: target.dataset.profileId } });
      break;
    case 'confirm-profile-delete': {
      if (sheet?.busy) break;
      const request = beginSheetRequest({});
      try {
        const profiles = await invoke('profiles.delete', { profileID: target.dataset.profileId });
        setState({ profiles, sheet: null, notice: { kind: 'info', message: 'Profile deleted. Client configurations were not changed.' } });
      } catch (error) {
        closeSheetAfterFailure(request, error);
      }
      break;
    }

    // On the matrix a row selects: the inspector beside it shows the server and
    // nothing modal opens (§7.1.2). Anywhere without an inspector — the client
    // screen — the same click still opens the detail sheet it always did.
    case 'open-server':
      if (state.panel === null) setState({ selectedServerId: target.dataset.serverId });
      else setState({ sheet: { kind: 'detail', serverId: target.dataset.serverId, scrollTop: 0 } });
      break;
    // "Expand" in the inspector: the existing full detail, over the matrix.
    case 'open-server-modal':
      setState({ sheet: { kind: 'detail', serverId: target.dataset.serverId, scrollTop: 0 } });
      break;
    case 'close-inspector':
      setState({ selectedServerId: null });
      break;
    case 'reset-matrix-filters':
      setState({ filter: '', scopeFilter: 'all', sourceFilter: 'all' });
      break;
    case 'close-sheet':
      // Only the backdrop itself closes; clicks inside the panel bubble up here
      // too and must be ignored. So must a drag that started inside the panel
      // (selecting text) and ended over the backdrop: the click then lands on
      // their common ancestor, the backdrop, and used to discard the draft.
      if (target.classList.contains('sheet-backdrop') && (event.target !== target || !pointerDownOnBackdrop)) break;
      // A sheet with a write in flight stays until the reply lands, so its
      // outcome has somewhere to go.
      if (sheet?.busy) break;
      closeCurrentSheet();
      break;
    case 'export-setup':
      await exportSetup();
      break;
    case 'preview-setup-import':
      await previewSetupImport();
      break;
    case 'apply-setup-import':
      await applySetupImport();
      break;

    case 'check-server':
      await checkServer(target.dataset.serverId);
      break;
    case 'open-authorization':
      await openAuthorization(target.dataset.serverId);
      break;
    case 'sign-in-remote':
      await signInRemote(target.dataset.serverId);
      break;
    case 'forget-remote-authorization':
      await forgetRemoteAuthorization(target.dataset.serverId);
      break;
    case 'check-all':
      await checkAll();
      break;
    case 'check-visible':
      await checkVisible();
      break;
    case 'copy-diagnostic': {
      const server = state.servers.find((entry) => entry.id === target.dataset.serverId);
      if (!server?.health) break;
      try {
        await invoke('clipboard.writeText', { text: diagnosticReport(server, state) });
        setState({ notice: { kind: 'info', message: `Copied the diagnostic report for “${server.name}”. Secret values, raw server output and URL paths and queries were omitted.` } });
      } catch (error) {
        reportFailure(error);
      }
      break;
    }

    case 'enable-gateway':
      await openGatewayPreview(target.dataset.serverId, target.dataset.clientId);
      break;
    case 'confirm-enable-gateway':
      await enableGateway(target.dataset.serverId, target.dataset.clientId, target.dataset.routeId);
      break;
    case 'restore-gateway':
      setState({ sheet: { kind: 'gatewayRestore', routeId: target.dataset.routeId, busy: false, error: null } });
      break;
    case 'confirm-restore-gateway':
      await restoreGateway(target.dataset.routeId);
      break;
    case 'repair-gateway':
      await repairGatewayRoute(target.dataset.routeId);
      break;
    case 'restore-all-gateway':
      setState({ sheet: { kind: 'gatewayRestoreAll', busy: false, error: null } });
      break;
    case 'confirm-restore-all-gateway':
      await restoreAllGateway();
      break;
    case 'choose-tools':
      openToolMask(target.dataset.routeId);
      break;
    case 'confirm-tool-mask':
      await saveToolMask(target.dataset.routeId);
      break;
    case 'choose-client-tools':
      openToolSwitch(target.dataset.serverId, target.dataset.clientId);
      break;
    case 'confirm-tool-switch':
      await saveToolSwitch(target.dataset.serverId, target.dataset.clientId);
      break;
    case 'undo-tool-switch':
      await undoToolSwitch(target.dataset.serverId, target.dataset.clientId, JSON.parse(target.dataset.disabledTools ?? '[]'));
      break;

    case 'add-server':
      openForm({});
      break;
    case 'form-manual':
      updateSheet({ step: 'form' });
      break;
    case 'catalog-pick':
      pickFromCatalog(target.dataset.catalogId);
      break;
    case 'edit-server': {
      const server = state.servers.find((entry) => entry.id === target.dataset.serverId);
      if (!server) break;
      setState({
        sheet: {
          kind: 'form',
          mode: 'edit',
          step: 'form',
          serverId: server.id,
          original: server.name,
          draft: draftFromServer(server),
          targets: [],
          errors: [],
          envHints: {},
          note: null,
          busy: false,
        },
      });
      break;
    }
    case 'delete-server':
      setState({ sheet: { kind: 'confirmDelete', serverId: target.dataset.serverId } });
      break;
    case 'confirm-delete':
      await confirmDelete(target.dataset.serverId);
      break;
    case 'remove-from-client':
      setState({
        sheet: {
          kind: 'confirmRemoveFromClient',
          serverId: target.dataset.serverId,
          clientId: target.dataset.clientId,
        },
      });
      break;
    case 'confirm-remove-from-client':
      await confirmRemoveFromClient(target.dataset.serverId, target.dataset.clientId);
      break;
    case 'submit-form':
      await submitForm();
      break;

    case 'draft-transport':
      updateDraft({ transport: target.dataset.value });
      break;
    case 'draft-arg-add':
      updateDraft({ args: [...sheet.draft.args, ''] });
      break;
    case 'draft-arg-remove':
      updateDraft({ args: sheet.draft.args.filter((_, i) => i !== Number(target.dataset.index)) });
      break;
    case 'draft-arg-trim':
      updateDraft({ args: sheet.draft.args.map((arg, i) => (i === Number(target.dataset.index) ? arg.trim() : arg)) });
      break;
    case 'draft-env-add':
      updateDraft({ env: [...sheet.draft.env, { key: '', value: '' }] });
      break;
    case 'draft-env-remove':
      updateDraft({ env: sheet.draft.env.filter((_, i) => i !== Number(target.dataset.index)) });
      break;
    }
  } catch (error) {
    // Delegated actions that call native directly still need the same visible
    // failure surface as the larger flows; an async event callback otherwise
    // becomes an unhandled rejection.
    reportFailure(error);
  }
});

// Where the press that ends in a click began; see `close-sheet`.
let pointerDownOnBackdrop = false;
root.addEventListener('pointerdown', (event) => {
  pointerDownOnBackdrop = event.target instanceof Element && event.target.classList.contains('sheet-backdrop');
}, true);

// Pointer listeners live only for the duration of a drag. The CSS custom
// property moves the edge without rebuilding the state-driven UI.
root.addEventListener('pointerdown', (event) => {
  const handle = event.target.closest?.('[data-action="resize-sidebar"]');
  if (!(handle instanceof HTMLElement) || event.button !== 0) return;

  event.preventDefault();
  const startX = event.clientX;
  const startWidth = currentSidebarWidth();

  // On the window, not the handle: any render during the drag (a notice timing
  // out, a health-progress push) replaces the handle element, which takes its
  // pointer capture and listeners with it and freezes the drag.
  document.body.classList.add('resizing-sidebar');
  const move = (moveEvent) => {
    if (moveEvent.pointerId !== event.pointerId) return;
    applySidebarWidth(startWidth + moveEvent.clientX - startX);
  };
  const finish = async (upEvent) => {
    if (upEvent.pointerId !== event.pointerId) return;
    window.removeEventListener('pointermove', move);
    window.removeEventListener('pointerup', finish);
    window.removeEventListener('pointercancel', finish);
    document.body.classList.remove('resizing-sidebar');
    await commitSidebarWidth(currentSidebarWidth());
  };

  window.addEventListener('pointermove', move);
  window.addEventListener('pointerup', finish);
  window.addEventListener('pointercancel', finish);
});

root.addEventListener('dblclick', async (event) => {
  if (!event.target.closest?.('[data-action="resize-sidebar"]')) return;
  event.preventDefault();
  await commitSidebarWidth(SIDEBAR_DEFAULT);
});

root.addEventListener('input', (event) => {
  const action = event.target.dataset.action;
  if (!action) return;

  const state = getState();
  const sheet = state.sheet;
  const value = event.target.value;
  const editDraft = (fields, extra = {}, redraw = false) => {
    recordSheetInput({ draft: { ...sheet.draft, ...fields }, errors: [], ...extra }, redraw || sheet.errors.length > 0);
  };
  switch (action) {
    case 'filter': {
      setState({ filter: value });
      break;
    }
    case 'draft-name':
      editDraft({ name: value });
      break;
    case 'draft-command':
      editDraft({ command: value });
      break;
    case 'draft-url':
      editDraft({ url: value });
      break;
    case 'draft-arg': {
      const args = [...sheet.draft.args];
      const index = Number(event.target.dataset.index);
      args[index] = value;
      // Marked as being typed in, so a stray-space hint waits for `change`.
      const previous = sheet.draft.args[index];
      const hadHint = sheet.editingArg !== index && previous.trim() !== '' && previous !== previous.trim();
      editDraft({ args }, { editingArg: index }, hadHint);
      break;
    }
    case 'draft-env-key': {
      const env = [...sheet.draft.env];
      const index = Number(event.target.dataset.index);
      const oldHint = sheet.envHints?.[env[index].key];
      env[index] = { ...env[index], key: value };
      editDraft({ env }, {}, oldHint !== sheet.envHints?.[value]);
      break;
    }
    case 'draft-env-value': {
      const env = [...sheet.draft.env];
      env[Number(event.target.dataset.index)] = { ...env[Number(event.target.dataset.index)], value };
      editDraft({ env });
      break;
    }
    case 'rotate-value':
      recordSheetInput({ value });
      break;
    case 'profile-name':
      recordSheetInput({ name: value });
      break;
    case 'profile-budget': {
      // Whole, non-negative tokens; the native payload is an integer.
      const tokenBudget = value === '' || !Number.isFinite(Number(value)) ? null : Math.max(0, Math.round(Number(value)));
      recordSheetInput({ tokenBudget }, value !== String(tokenBudget ?? ''));
      break;
    }
    case 'agent-import-json':
      recordSheetInput({ json: value, preview: null, error: null }, Boolean(sheet.preview || sheet.error));
      break;
  }
});

// A native refresh can replace a field mid-edit. Check focus after the
// replacement so a stray-space hint only appears when the user really leaves.
function leaveArgumentFieldLater(index) {
  window.setTimeout(() => {
    const sheet = getState().sheet;
    if (sheet?.editingArg !== Number(index)) return;
    const active = document.activeElement;
    if (active?.dataset?.action === 'draft-arg' && active.dataset.index === index) return;
    const argument = sheet.draft.args[sheet.editingArg];
    recordSheetInput({ editingArg: null }, Boolean(argument?.trim() && argument !== argument.trim()));
  }, 0);
}

root.addEventListener('focusout', (event) => {
  if (event.target.dataset?.action === 'draft-arg') leaveArgumentFieldLater(event.target.dataset.index);
});

root.addEventListener('change', (event) => {
  const sheet = getState().sheet;
  // The matrix filters are `<select>`s: the page reacts to the committed value,
  // after the native menu has closed, never to keystrokes inside it (§10.1).
  if (event.target.dataset.action === 'draft-arg' && sheet?.draft) {
    // Typing stays quiet so a space on the way to `--port` is not flagged mid-word.
    leaveArgumentFieldLater(event.target.dataset.index);
  } else if (['project-copy-source', 'project-copy-target'].includes(event.target.dataset.action) && sheet?.kind === 'projectCopy' && !sheet.busy) {
    const key = event.target.dataset.action === 'project-copy-source' ? 'sourceId' : 'targetId';
    updateSheet({ [key]: event.target.value, preview: null, error: null });
  } else if (event.target.dataset.action === 'scope-filter') {
    setState({ scopeFilter: event.target.value });
  } else if (event.target.dataset.action === 'source-filter') {
    setState({ sourceFilter: event.target.value });
  } else if (event.target.dataset.action === 'row-density') {
    setState({ density: event.target.value === 'compact' ? 'compact' : 'comfortable' });
  } else if (event.target.dataset.action === 'draft-target') {
    const clientId = event.target.dataset.clientId;
    const targets = event.target.checked
      ? [...sheet.targets, clientId]
      : sheet.targets.filter((id) => id !== clientId);
    updateSheet({ targets, errors: [] });
  } else if (event.target.dataset.action === 'rotate-secret-store') {
    updateSheet({ storeInSecretStore: event.target.checked });
  } else if (event.target.dataset.action === 'profile-server') {
    const serverId = event.target.dataset.serverId;
    const serverIDs = event.target.checked
      ? [...sheet.serverIDs, serverId]
      : sheet.serverIDs.filter((id) => id !== serverId);
    updateSheet({ serverIDs, error: null });
  } else if (event.target.dataset.action === 'profile-client') {
    updateSheet({ clientId: event.target.value });
  } else if (event.target.dataset.action === 'toggle-mask-tool') {
    const toolName = event.target.dataset.toolName;
    const selected = sheet.selected.includes(toolName)
      ? sheet.selected.filter((name) => name !== toolName)
      : [...sheet.selected, toolName];
    updateSheet({ selected, error: null });
  } else if (
    event.target.dataset.action === 'agent-import-client' ||
    event.target.dataset.action === 'library-client'
  ) {
    const selected = getState().sheet?.clientIDs ?? [];
    const clientIDs = event.target.checked
      ? [...selected, event.target.dataset.clientId]
      : selected.filter((id) => id !== event.target.dataset.clientId);
    updateSheet({ clientIDs: [...new Set(clientIDs)], preview: null, error: null });
  }
});

// Scroll and disclosure state belong to the sheet, just like an unfinished form
// value. Recording them must stay quiet: rendering in response to the scroll
// event would replace the element currently being scrolled and create a loop.
root.addEventListener('scroll', (event) => {
  const sheet = getState().sheet;
  if (!sheet || !event.target.classList?.contains('sheet-body')) return;
  sheet.scrollTop = event.target.scrollTop;
}, true);

root.addEventListener('toggle', (event) => {
  const { toolName, serverId } = event.target.dataset ?? {};
  if (!toolName || !serverId) return;
  // Keyed by server and tool, in state: the inspector and the detail sheet draw
  // the same rows, and either one folding a tool folds it in both.
  setToolOpen(serverId, toolName, event.target.open);
}, true);

document.addEventListener('keydown', (event) => {
  if (event.target instanceof HTMLElement &&
      event.target.dataset.action === 'resize-sidebar' &&
      event.key in { ArrowLeft: true, ArrowRight: true }) {
    event.preventDefault();
    const direction = event.key === 'ArrowLeft' ? -1 : 1;
    void commitSidebarWidth(currentSidebarWidth() + direction * 16);
    return;
  }
  if (event.key === 'Escape' && getState().sheet) {
    event.preventDefault();
    // Same rule as the Close button: not while the sheet is waiting on a write.
    if (!getState().sheet.busy) closeCurrentSheet();
    return;
  }
  if (event.key !== 'Tab' || !getState().sheet) return;

  const panel = root.querySelector('.sheet');
  if (!panel) return;
  const focusable = [...panel.querySelectorAll(
    'button:not(:disabled), input:not(:disabled), select:not(:disabled), textarea:not(:disabled), [tabindex]:not([tabindex="-1"])',
  )].filter((node) => node instanceof HTMLElement);
  if (focusable.length === 0) {
    event.preventDefault();
    panel.focus();
    return;
  }

  const first = focusable[0];
  const last = focusable[focusable.length - 1];
  if (!panel.contains(document.activeElement)) {
    event.preventDefault();
    first.focus();
  } else if (event.shiftKey && (document.activeElement === first || document.activeElement === panel)) {
    event.preventDefault();
    last.focus();
  } else if (!event.shiftKey && document.activeElement === last) {
    event.preventDefault();
    first.focus();
  }
});

// Menu bar events. The UI reacts to intent, not to keystrokes — the native side
// owns the shortcuts (§3).
on('menu.refresh', refresh);
on('menu.find', () => {
  root.querySelector('[data-action="filter"]')?.focus();
});

// A watched file changed, whoever changed it (§6.4).
on('configs.changed', (state) => {
  applyState(state);
  reloadActivePanel().catch(() => {});
});

// Settings live in the native window, so reflect a saved choice in the open
// web view instead of waiting for its next navigation or app launch (§7.6).
on('settings.changed', (settings) => {
  applyTheme(settings.theme);
  applySidebarWidth(settings.sidebarWidth);
  setState({ settings });
});

// Which server "Check all" is currently waiting on. A ten-second stall with no
// explanation reads as a hang.
on('health.progress', (progress) => setState({ healthProgress: progress }));

// Native download progress contains only a safe phase, counters and ratio.
on('updates.progress', (progress) => setState({ updateProgress: progress }));

/// The web layer never decides the theme; it renders what the native side says
/// the user chose, and `system` means "leave it to the OS" (§3).
function applyTheme(theme) {
  document.documentElement.dataset.theme = theme ?? 'system';
}

if (isStubbed) {
  document.body.dataset.stubbed = 'true';
}

load();
