const modeDescriptions = {
		Ask: "Answer questions and explain; Visual Studio controls tool access and edits.",
		Edit: "Focus on requested code changes and use only tools supplied and authorized by Visual Studio.",
		Agent: "Work through the task in steps using only tools supplied and authorized by Visual Studio.",
		Autopilot: "Complete the task end-to-end without avoidable clarification, within Visual Studio's tool permissions."
};

const form = document.getElementById("settings-form");
const modelSelect = document.getElementById("model");
const modeSelect = document.getElementById("mode");
const keyInput = document.getElementById("api-key");
const keyState = document.getElementById("key-state");
const clearKeyButton = document.getElementById("clear-key");
const saveStatus = document.getElementById("save-status");
let savedKeyConfigured = false;
let shouldClearKey = false;

function formatNumber(value) {
		return new Intl.NumberFormat().format(value || 0);
}

function formatMoney(value) {
		return new Intl.NumberFormat(undefined, { style: "currency", currency: "USD", maximumFractionDigits: 6 }).format(value || 0);
}

function setStatus(message, isError = false) {
		saveStatus.textContent = message;
		saveStatus.classList.toggle("error-text", isError);
}

function addModelOption(id, ownedBy) {
		let option = Array.from(modelSelect.options).find(item => item.value === id);
		if (!option) {
				option = document.createElement("option");
				option.value = id;
				modelSelect.append(option);
		}
		option.textContent = ownedBy ? `${id}  ·  ${ownedBy}` : id;
}

function renderActivity(entries) {
		const body = document.getElementById("activity-list");
		body.replaceChildren();
		if (!entries || entries.length === 0) {
				const row = document.createElement("tr");
				const cell = document.createElement("td");
				cell.colSpan = 5;
				cell.className = "empty-state";
				cell.textContent = "No requests recorded yet. Start a Copilot Chat conversation to see activity here.";
				row.append(cell);
				body.append(row);
				return;
		}

		for (const entry of entries) {
				const row = document.createElement("tr");
				const time = document.createElement("td");
				time.textContent = new Date(entry.timestamp).toLocaleString();
				const model = document.createElement("td");
				model.className = "activity-model";
				const modelName = document.createElement("strong");
				modelName.textContent = entry.model;
				const modeName = document.createElement("span");
				modeName.textContent = entry.mode;
				model.append(modelName, modeName);
				const tokens = document.createElement("td");
				tokens.textContent = formatNumber((entry.promptTokens || 0) + (entry.completionTokens || 0));
				const cost = document.createElement("td");
				cost.textContent = formatMoney(entry.estimatedCostUsd);
				const status = document.createElement("td");
				const badge = document.createElement("span");
				badge.className = entry.succeeded ? "status-badge success" : "status-badge failed";
				badge.textContent = entry.succeeded ? "OK" : "ERROR";
				if (entry.error) {
						badge.title = entry.error;
				}
				status.append(badge);
				row.append(time, model, tokens, cost, status);
				body.append(row);
		}
}

function renderDashboard(state) {
		document.getElementById("total-requests").textContent = formatNumber(state.totals.requests);
		document.getElementById("total-tokens").textContent = formatNumber(state.totals.promptTokens + state.totals.completionTokens);
		document.getElementById("prompt-tokens").textContent = formatNumber(state.totals.promptTokens);
		document.getElementById("completion-tokens").textContent = formatNumber(state.totals.completionTokens);
		document.getElementById("total-cost").textContent = formatMoney(state.totals.estimatedCostUsd);
		document.getElementById("active-model").textContent = state.model;
		addModelOption(state.model);
		modelSelect.value = state.model;
		modeSelect.value = state.mode;
		document.getElementById("input-rate").value = state.inputUsdPerMillionTokens;
		document.getElementById("output-rate").value = state.outputUsdPerMillionTokens;
		savedKeyConfigured = state.apiKeyConfigured;
		keyState.textContent = savedKeyConfigured ? "API key saved" : "API key required";
		keyState.classList.toggle("key-ready", savedKeyConfigured);
		clearKeyButton.hidden = !savedKeyConfigured;
		renderActivity(state.activity);
}

async function refreshDashboard() {
		const response = await fetch("/api/dashboard", { cache: "no-store" });
		if (!response.ok) {
				throw new Error("Could not load dashboard data.");
		}
		renderDashboard(await response.json());
}

async function loadModels() {
		const button = document.getElementById("refresh-models");
		button.disabled = true;
		button.textContent = "Loading...";
		try {
				const response = await fetch("/api/models", { cache: "no-store" });
				const result = await response.json();
				if (!response.ok) {
						throw new Error(result.error || result.title || "Could not load models.");
				}
				for (const model of result) {
						addModelOption(model.id, model.ownedBy);
				}
				setStatus(`${result.length} models loaded.`, false);
		} catch (error) {
				setStatus(error.message, true);
		} finally {
				button.disabled = false;
				button.textContent = "Load models";
		}
}

form.addEventListener("submit", async event => {
		event.preventDefault();
		const button = document.getElementById("save-settings");
		button.disabled = true;
		setStatus("Saving...");
		try {
				const response = await fetch("/api/settings", {
						method: "POST",
						headers: { "Content-Type": "application/json" },
						body: JSON.stringify({
								model: modelSelect.value,
								mode: modeSelect.value,
								inputUsdPerMillionTokens: Number(document.getElementById("input-rate").value),
								outputUsdPerMillionTokens: Number(document.getElementById("output-rate").value),
								apiKey: keyInput.value,
								clearApiKey: shouldClearKey
						})
				});
				const result = await response.json();
				if (!response.ok) {
						throw new Error(result.error || "Could not save settings.");
				}
				keyInput.value = "";
				shouldClearKey = false;
				renderDashboard(result);
				setStatus("Settings saved.");
		} catch (error) {
				setStatus(error.message, true);
		} finally {
				button.disabled = false;
		}
});

document.getElementById("refresh-models").addEventListener("click", loadModels);
document.getElementById("refresh-dashboard").addEventListener("click", async () => {
		try {
				await refreshDashboard();
		} catch (error) {
				setStatus(error.message, true);
		}
});

modeSelect.addEventListener("change", () => {
		document.getElementById("mode-hint").textContent = modeDescriptions[modeSelect.value];
});

clearKeyButton.addEventListener("click", () => {
		shouldClearKey = true;
		keyInput.value = "";
		keyState.textContent = "Key will be removed when saved";
		clearKeyButton.hidden = true;
		setStatus("Save settings to remove the stored key.");
});

keyInput.addEventListener("input", () => {
		if (keyInput.value) {
				shouldClearKey = false;
				clearKeyButton.hidden = !savedKeyConfigured;
				keyState.textContent = savedKeyConfigured ? "Saved key will be replaced" : "New key ready to save";
		}
});

document.getElementById("toggle-key").addEventListener("click", event => {
		const visible = keyInput.type === "text";
		keyInput.type = visible ? "password" : "text";
		event.currentTarget.textContent = visible ? "Show" : "Hide";
});

document.getElementById("copy-endpoint").addEventListener("click", async event => {
		const endpoint = `${window.location.origin}/v1`;
		try {
				await navigator.clipboard.writeText(endpoint);
				event.currentTarget.textContent = "COPIED";
				setTimeout(() => { event.currentTarget.textContent = "COPY"; }, 1400);
		} catch {
				setStatus("Clipboard access was denied. Copy the endpoint URL manually.", true);
		}
});

document.getElementById("endpoint-url").textContent = `${window.location.origin}/v1`;
document.getElementById("mode-hint").textContent = modeDescriptions[modeSelect.value];
refreshDashboard().then(() => {
		if (savedKeyConfigured) {
				loadModels();
		}
}).catch(error => setStatus(error.message, true));
