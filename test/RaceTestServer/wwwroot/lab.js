"use strict";

const el = id => document.getElementById(id);
const admin = location.pathname === "/";
const createPage = location.pathname === "/races/create";
const lobby = location.pathname === "/races";
const detail = !admin && !createPage && !lobby;
let selected = new URLSearchParams(location.search).get("room") || "";
if (detail) selected = location.pathname.split("/")[2];
let current = null;
let lastState = null;
let roomRows = new Map();
let renderedRoom = null;
let serverClock = 0;
let clientClock = 0;

el("create-panel").hidden = !(admin || createPage);
el("lobby-panel").hidden = !lobby;
el("room-panel").hidden = !(admin || detail);
el("room-actions").hidden = !admin;
el("picker").hidden = !admin;
el("faults").hidden = !admin;

function showError(message) {
  el("error").textContent = message;
  el("error").hidden = !message;
}

async function post(action, values = {}) {
  showError("");
  try {
    const response = await fetch("/control", {
      method: "POST", headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ action, room: selected, ...values })
    });
    const result = response.headers.get("content-type")?.includes("json") ? await response.json() : {};
    if (!response.ok) throw new Error(result.error || `Request failed (${response.status})`);
    if (result.id) {
      if (!admin) location.assign(`/races/${result.id}`);
      else selected = result.id;
    }
    await refresh();
  } catch (error) { showError(error.message); }
}

function number(input) { return input.value === "" ? null : input.valueAsNumber; }
function statusCells(row, values) {
  values.forEach(text => {
    const cell = row.insertCell();
    cell.textContent = text;
  });
}

function initializeParticipants(room, users) {
  const headings = admin ?
    ["Runner", "Status", "Set status", "Split", "Splits", "Time ms", "Estimate ms", "Final ms", ""] :
    ["Runner", "Status", "Split", "Time ms", "Final ms"];
  const head = document.createElement("tr");
  for (const label of headings) {
    const cell = document.createElement("th");
    cell.textContent = label;
    head.append(cell);
  }
  el("participants-head").replaceChildren(head);
  el("participants").replaceChildren();
  roomRows = new Map();
  const statuses = ["", "joined", "unjoined", "ready", "started", "finished", "confirmed", "abandoned",
    "undo-finish", "undo-confirm", "undo-abandon"];
  for (const user of users) {
    const row = el("participants").insertRow();
    statusCells(row, [user, ""]);
    roomRows.set(user, row);
    if (!admin) { statusCells(row, ["", "", ""]); continue; }
    const select = document.createElement("select");
    select.ariaLabel = `Set status for ${user}`;
    statuses.forEach(status => select.add(new Option(status || "Keep status", status)));
    row.insertCell().append(select);
    const inputs = ["Split", "Total splits", "Current time", "Estimated finish", "Final time"].map(label => {
      const input = document.createElement("input");
      input.type = "number";
      input.ariaLabel = `${user} ${label}`;
      row.insertCell().append(input);
      return input;
    });
    const button = document.createElement("button");
    button.textContent = "Apply";
    button.onclick = () => post("participant", {
      user, status: select.value || null, split: number(inputs[0]), total: number(inputs[1]),
      time: number(inputs[2]), estimate: number(inputs[3]), finalTime: number(inputs[4])
    });
    row.insertCell().append(button);
  }
  renderedRoom = room?.raceId;
}

function paintClock() {
  if (!lastState) return;
  const utc = serverClock + (performance.now() - clientClock);
  const start = current?.startTime && Date.parse(current.startTime);
  const remaining = current?.status === "starting" && start ? ` · Remaining ${Math.max(0, (start - utc) / 1000).toFixed(2)} s` : "";
  el("race-clock").textContent = `UTC ${new Date(utc).toISOString()} · Start ${current?.startTime || "—"}${remaining}`;
}

function paint(state) {
  if (admin) {
    if (!state.rooms.some(room => room.raceId === selected)) selected = state.rooms[0]?.raceId || "";
    const rooms = state.rooms.map(room => new Option(`${room.customName} (${room.raceId})`, room.raceId, false, room.raceId === selected));
    if (el("room").options.length !== rooms.length || rooms.some((room, i) =>
      room.value !== el("room").options[i].value || room.text !== el("room").options[i].text)) el("room").replaceChildren(...rooms);
    el("room").value = selected;
    el("empty-list").checked = state.emptyList;
    el("counts").textContent = `Sockets ${state.sockets} · Accepted ${state.accepts} · Closed ${state.departures} · Refused ${state.denied} · HTTP ${state.httpCount} · Events ${state.events} · Deliveries ${state.deliveries} · Heartbeats ${state.heartbeats}`;
    el("log").textContent = state.log.join("\n");
  }
  if (lobby) {
    el("lobby").replaceChildren(...state.rooms.filter(room => room.visible).map(room => {
      const item = document.createElement("li");
      const link = document.createElement("a");
      link.href = `/races/${room.raceId}`;
      link.textContent = `${room.customName} · ${room.status}`;
      item.append(link);
      return item;
    }));
  }
  current = state.rooms.find(room => room.raceId === selected);
  el("room-title").textContent = current?.customName || "Room unavailable";
  el("room-status").textContent = current ? `${current.raceId} · ${current.status} · ${current.countdownSeconds} s · ${current.participantCount} participants` : "";
  el("auto-start").checked = !!current?.autoStart;
  el("self-actions").hidden = !current;
  if ((admin || detail) && renderedRoom !== current?.raceId) initializeParticipants(current, admin ?
    state.users : (current?.participants || []).map(runner => runner.user));
  if (detail && current) {
    const users = current.participants.map(runner => runner.user);
    if (users.length !== roomRows.size || users.some(user => !roomRows.has(user))) initializeParticipants(current, users);
  }
  for (const [user, row] of roomRows) {
    const runner = current?.participants.find(person => person.user === user);
    row.cells[1].textContent = runner?.status || "Not joined";
    const values = [runner?.liveData?.currentSplitIndex, runner?.liveData?.totalSplits, runner?.liveData?.currentTime,
      runner?.liveData?.estimatedFinishTime, runner?.finalTime];
    if (admin) row.querySelectorAll("input").forEach((input, index) => input.placeholder = values[index] ?? "—");
    else [values[0], values[2], values[4]].forEach((value, i) => row.cells[i + 2].textContent = value ?? "—");
  }
  paintClock();
}

let loading = false;
async function refresh() {
  if (loading) return;
  loading = true;
  try {
    const response = await fetch("/state");
    if (!response.ok) throw new Error(`State request failed (${response.status})`);
    lastState = await response.json();
    serverClock = Date.parse(lastState.now);
    clientClock = performance.now();
    paint(lastState);
  } catch (error) { showError(error.message); }
  finally { loading = false; }
}

el("create-form").addEventListener("submit", event => {
  event.preventDefault();
  post("create", { name: el("race-name").value, flag: el("race-visible").checked, team: el("race-team").checked });
});
el("room").addEventListener("change", () => { selected = el("room").value; if (lastState) paint(lastState); });
el("auto-start").addEventListener("change", event => post("auto-start", { flag: event.target.checked }));
el("empty-list").addEventListener("change", event => post("empty-list", { flag: event.target.checked }));
document.querySelectorAll("button[data-self]").forEach(button =>
  button.addEventListener("click", () => post("participant", { status: button.dataset.self, finalTime: number(el("self-final")) })));
document.querySelectorAll("button[data-action]").forEach(button => button.addEventListener("click", () => {
  const action = button.dataset.action;
  const value = action === "countdown" ? number(el("seconds")) :
    action === "fail-http" ? Number(el("http-status").value) : number(el("delay"));
  post(action, { value });
}));
refresh();
setInterval(refresh, 700);
setInterval(paintClock, 80);
