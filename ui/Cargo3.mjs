/*
 * Cities: Skylines II UI Module
 * Id: MSA.Cargo3.Briar
 * Author: MSA
 * Version: 0.4.27
 * Dependencies:
 */
const React = window.React;
const { bindValue, trigger, useValue } = window["cs2/api"];
const h = React.createElement;
const group = "Cargo3Briar";
const uiVersion = "0.4.27";
const pageBinding = bindValue(group, "page", "{}");
const policyBinding = bindValue(group, "policyPage", "{}");
const partnerWarningsBinding = bindValue(group, "partnerWarningsPage", "{}");
const districtBinding = bindValue(group, "districtPage", "{}");
const buildingCopyBinding = bindValue(group, "buildingCopyPage", "{}");
const stockGroup = "MSAStockTools";
const stockBinding = bindValue(stockGroup, "state", "{}");
const cityBookingsBinding = bindValue(stockGroup, "cityBookingsState", "{}");
const roles = {
    Commercial: "Commercial",
    Office: "Office",
    Industry: "Industry",
    Signature: "Signature company",
    Extractor: "Extractor",
    Cargo: "Cargo terminal",
    Warehouse: "Warehouse"
};
const modeChoices = [0, 5, 2, 3, 1, 4];
const modeLabels = {
    0: "Trade as usual", 1: "Selected partners or districts",
    2: "Selected partners only", 3: "Selected districts only", 5: "Prefer with wait",
    6: "Legacy preference"
};
const modeLabel = (mode, direction) => mode === 4
    ? (direction === "buy" ? "No buying" : "No selling")
    : modeLabels[mode] ?? modeLabels[0];
const sourceChoices = [[0, "Any supplier"], [1, "Local extractors only"], [2, "Local terminals and warehouses only"]];
const recipientChoices = [[1, "Any recipient"], [2, "Consumers only"]];
const goodsNames = {
    Ore: "Metal Ore", Oil: "Crude Oil", Financial: "Financial Services", Telecom: "Telecommunications"
};
const border = "1rem solid #44677a";
const list = { display: "flex", flexWrap: "wrap", gap: "4rem" };
const column = { display: "flex", flexDirection: "column", gap: "8rem" };
const oneLine = { display: "flex", alignItems: "center", gap: "8rem", justifyContent: "space-between" };
const panelStyle = {
    ...column,
    position: "fixed",
    right: "340rem",
    top: "62rem",
    zIndex: 500,
    padding: "14rem",
    width: "410rem",
    maxWidth: "54vw",
    maxHeight: "78vh",
    overflow: "auto",
    border,
    borderRadius: "7rem",
    color: "#edf5fb",
    backgroundColor: "#102938",
    fontSize: "14rem"
};
const dim = { color: "#a9becd" };
const selectedStyle = { backgroundColor: "#295368", borderColor: "#8cc8e5" };
const box = { ...column, border, padding: "8rem", borderRadius: "5rem" };
const cargoList = { ...column, gap: "0" };
const cargoRow = { ...oneLine, alignItems: "center", gap: "4rem", minHeight: "25rem", fontSize: "11rem" };
const cargoCell = { minWidth: 0, overflowWrap: "break-word" };
const tradeColumns = [
    { id: "resource", label: "Resource", flex: "1 1 0" },
    { id: "buy", label: "Buy", flex: "1.03 1 0" },
    { id: "sell", label: "Sell", flex: "1.27 1 0" }
];
const cargoColumns = [...tradeColumns, { id: "refill", label: "Refill (t)", flex: "1.17 1 0" }];
const companyColumns = [...tradeColumns, { id: "refill", label: "Refill (%)", flex: "1.17 1 0" }];
const minimumColumn = { id: "minimum", label: "Min. order (t)", flex: "0.51 1 0" };
const cargoInventoryColumns = [...cargoColumns, minimumColumn];
const companyInventoryColumns = [...companyColumns, minimumColumn];
const refillFields = [["minKg", "Start"], ["targetKg", "Target"], ["maxKg", "Max"]];
const companyRefillFields = [["minPercent", "Start"], ["targetPercent", "Target"]];
const refillLine = { display: "flex", width: "100%", textAlign: "center" };
const refillCell = { minWidth: 0, flex: "1 1 0", fontVariantNumeric: "tabular-nums" };
const bookingLine = { ...oneLine, padding: "2rem 4rem", gap: "6rem", fontSize: "12rem" };
const bookingDirection = { flex: "0 0 42rem" };
const bookingTerminal = { flex: "1 1 0rem", minWidth: 0, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" };
const bookingVolume = { flex: "0 0 57rem", whiteSpace: "nowrap", textAlign: "right" };
const counterpartLine = { ...dim, display: "flex", gap: "3rem", fontSize: "10rem", lineHeight: "12rem" };
const counterpartName = { minWidth: 0, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" };
const emptyCell = "—";
const tons = kilograms => String(kilograms / 1000);
const wholeTons = kilograms => kilograms == null ? emptyCell
    : kilograms > 0 && kilograms < 1000 ? "<1" : String(Math.round(kilograms / 1000));

function compareLabels(left, right) {
    const a = left.toLowerCase();
    const b = right.toLowerCase();
    return a < b ? -1 : a > b ? 1 : 0;
}

function compareOverviewRows(left, right, sort, storage) {
    const { column, descending } = sort;
    let comparison = 0;
    if (column === "refill") {
        const values = item => storage ? item.summary :
            item.summary?.stockLevels?.mode === "Cargo" ? item.summary.stockLevels : null;
        const a = values(left);
        const b = values(right);
        for (const [key] of storage ? refillFields : companyRefillFields) {
            comparison = (a?.[key] ?? -1) - (b?.[key] ?? -1);
            if (comparison) break;
        }
    } else if (column === "minimum") {
        comparison = (left.summary?.stockLevels?.minOrderKg ?? 0) - (right.summary?.stockLevels?.minOrderKg ?? 0);
    } else if (column !== "resource") {
        comparison = compareLabels(modeLabel(left.summary?.[column + "Mode"] ?? 0, column),
            modeLabel(right.summary?.[column + "Mode"] ?? 0, column));
    } else {
        comparison = compareLabels(recipeLabel(left.goods), recipeLabel(right.goods));
    }
    return comparison ? comparison * (descending ? -1 : 1)
        : compareLabels(recipeLabel(left.goods), recipeLabel(right.goods));
}

function counterpartSummary(label, names) {
    if (!names?.length) return null;
    const groupLabel = names.length === 1 ? label : label + "s";
    return h("span", { style: counterpartLine, title: groupLabel + ": " + names.join(", ") },
        h("span", { style: counterpartName }, groupLabel + ": " + names[0]),
        names.length > 1 && h("span", { style: { flexShrink: 0 } }, "+" + (names.length - 1)));
}

function tradeSummary(summary, direction) {
    const mode = summary?.[direction + "Mode"] ?? 0;
    const selected = mode !== 0 && mode !== 4;
    return h(React.Fragment, null,
        modeLabel(mode, direction),
        selected && mode !== 3 && counterpartSummary("Partner", summary?.[direction + "Partners"]),
        selected && mode !== 2 && counterpartSummary("District", summary?.[direction + "Districts"]));
}

const inputStyle = {
    width: "80rem", padding: "3rem", border,
    borderRadius: "3rem", color: "#edf5fb", backgroundColor: "#172d3b"
};
const stockFields = [
    ["minPercent", "Order below", "%"],
    ["targetPercent", "Refill to", "%"],
    ["minOrderKg", "Minimum order", "t"]
];
const lists = [
    "buyPartners", "sellPartners", "buyDistricts", "sellDistricts",
    "buyDeniedPartners", "sellDeniedPartners", "buyDeniedDistricts", "sellDeniedDistricts"
];
const bulkLabels = {
    buyMode: "Buy rule", sellMode: "Sell rule",
    buySource: "Supplier type", sellConsumerMode: "Recipient type",
    buyPartners: "Suppliers", sellPartners: "Customers",
    buyDistricts: "Buying districts", sellDistricts: "Selling districts",
    buyDeniedPartners: "Excluded suppliers", sellDeniedPartners: "Excluded customers",
    buyDeniedDistricts: "Excluded buying districts", sellDeniedDistricts: "Excluded selling districts"
};
const tradeFields = ["buyMode", "sellMode", "buySource", "sellConsumerMode", ...lists];
const terminalScroll = { ...column, minHeight: 0, minWidth: 0, flex: "1 1 0rem", overflow: "auto" };
let copiedTradeRule = null;
const run = (command, value) => value === undefined ? trigger(group, command) : trigger(group, command, value);
const stop = event => event.stopPropagation();
const policyClick = action => event => {
    event?.stopPropagation();
    action();
};
const controlLabel = "Supply Control";
const policyToolsLabel = "Export/Import Policies";
const reviewSaveLabel = "Review and SAVE changes";
const isStorage = role => role === "Cargo" || role === "Warehouse";
const recipeLabel = key => goodsNames[key] || key.replace(/([a-z])([A-Z])/g, "$1 $2");
const levelsText = levels => {
    if (levels?.mode === "Tonnes") return tons(levels.minKg) + "–" + tons(levels.targetKg) + " t";
    return levels?.mode === "Cargo" && Number.isFinite(levels.minPercent) && Number.isFinite(levels.targetPercent)
        ? levels.minPercent + "%–" + levels.targetPercent + "%" : "Vanilla";
};

function button(label, onClick, { active = false, disabled = false, key = label, pressed, compact = false,
    title, ariaLabel, expanded, style } = {}) {
    return h("button", {
        key, type: "button", onClick, disabled, title, onMouseDown: stop,
        "aria-label": ariaLabel, "aria-expanded": expanded, "aria-pressed": pressed,
        style: {
            padding: "4rem 8rem", color: "#edf5fb", backgroundColor: "#203c4d", border,
            borderRadius: "4rem", fontSize: "13rem", whiteSpace: "normal",
            ...(compact ? { padding: "2rem 5rem", fontSize: "11rem", textAlign: "left", overflowWrap: "break-word", minWidth: 0 } : {}),
            ...(active ? selectedStyle : {}), opacity: disabled ? .45 : 1, ...style
        }
    }, label);
}

function toolbarButton(onClick, active, [first, second] = ["Supply", "Chain"]) {
    return h("button", {
        type: "button", "aria-label": second ? first + " " + second : first, "aria-pressed": active,
        onClick, onMouseDown: stop,
        style: {
            display: "flex", flexDirection: "column", alignItems: "center", justifyContent: "center",
            alignSelf: "flex-start", boxSizing: "border-box", flexShrink: 0,
            width: second ? "42rem" : "60rem", height: "42rem", margin: 0, padding: 0,
            color: "#ffffff", backgroundColor: active ? "#127899" : "#1887a8",
            border: "1rem solid #64cbe9", borderRadius: "6rem",
            fontSize: "10rem", lineHeight: "11rem", fontWeight: 600, cursor: "pointer"
        }
    }, h("span", null, first), second && h("span", null, second));
}

function resourceCheckbox(resource, checked, onClick) {
    return h("button", {
        type: "button", role: "checkbox", "aria-checked": checked, "aria-label": "Select " + recipeLabel(resource),
        onClick, onMouseDown: stop,
        style: {
            width: "18rem", height: "18rem", flexShrink: 0, padding: 0, borderRadius: "3rem",
            fontSize: "13rem", lineHeight: "15rem", cursor: "pointer", color: "#f0fff2",
            backgroundColor: checked ? "#197342" : "#203c4d",
            border: checked ? "1rem solid #91e3a8" : border
        }
    }, checked ? "✓" : "");
}

function readPage(value) {
    try { return JSON.parse(value || "{}") || {}; }
    catch { return {}; }
}

const policyList = value => Array.isArray(value) ? value.filter(item => typeof item === "string") : [];

function makeDraft(rule) {
    const draft = {
        buyMode: rule?.buyMode ?? 0,
        sellMode: rule?.sellMode ?? 0,
        buySource: rule?.buySource ?? 0,
        sellConsumerMode: rule?.sellConsumerMode ?? 0
    };
    for (const field of lists) draft[field] = rule?.[field] ?? [];
    return draft;
}

function percent(value) {
    const input = String(value ?? "").trim();
    if (!/^\d+$/.test(input)) return null;
    const number = Number(input);
    return number <= 100 ? number : null;
}

function kilograms(value) {
    const input = String(value ?? "").trim().replace(",", ".");
    if (!/^\d+(?:\.\d{1,3})?$/.test(input)) return null;
    const [tons, decimals = ""] = input.split(".");
    const kg = Number(tons) * 1000 + Number(decimals.padEnd(3, "0"));
    return Number.isSafeInteger(kg) && kg <= 2147483647 ? kg : null;
}

function useMovablePanels() {
    return React.useRef(Object.create(null)).current;
}

function PanelFrame({ frames, panelKey, title, label, style, close, closeStyle, actions, bodyKey, bodyStyle,
    tableLabel, tableHeader, footer, fitContent, children }) {
    const panel = React.useRef(null);
    const finishDrag = React.useRef(null);
    const [position, setPosition] = React.useState(() => frames[panelKey] ?? null);
    const edge = 8;
    const scrollStyle = fitContent ? { ...terminalScroll, flex: "0 1 auto" } : terminalScroll;

    function place(view, bounds, x, y) {
        const limit = (value, end, size) => Math.max(edge, Math.min(value, end - size - edge));
        const next = { x: limit(x, view.innerWidth, bounds.width), y: limit(y, view.innerHeight, bounds.height) };
        if (next.x === frames[panelKey]?.x && next.y === frames[panelKey]?.y) return;
        frames[panelKey] = next;
        setPosition(next);
    }

    React.useEffect(() => {
        const node = panel.current;
        const view = node?.ownerDocument?.defaultView ?? window;
        if (!node?.getBoundingClientRect || !view.addEventListener || !view.removeEventListener) return;
        const fit = () => {
            const bounds = node.getBoundingClientRect();
            if (bounds.width <= 0 || bounds.height <= 0) return;
            if (bounds.left < edge || bounds.top < edge ||
                bounds.right > view.innerWidth - edge || bounds.bottom > view.innerHeight - edge) {
                place(view, bounds, bounds.left, bounds.top);
            }
        };
        const resize = () => {
            finishDrag.current?.();
            fit();
        };
        const observer = typeof view.ResizeObserver === "function" ? new view.ResizeObserver(fit) : null;
        observer?.observe(node);
        view.addEventListener("resize", resize);
        fit();
        return () => {
            finishDrag.current?.();
            view.removeEventListener("resize", resize);
            observer?.disconnect();
        };
    }, []);

    function startDrag(event) {
        const node = panel.current;
        if (event.button !== 0 || !node?.getBoundingClientRect) return;
        const document = node.ownerDocument ?? window.document;
        const view = document?.defaultView ?? window;
        if (!document?.addEventListener || !document.removeEventListener ||
            !view.addEventListener || !view.removeEventListener) return;
        const bounds = node.getBoundingClientRect();
        const offsetX = event.clientX - bounds.left;
        const offsetY = event.clientY - bounds.top;
        finishDrag.current?.();
        const finish = () => {
            document.removeEventListener("mousemove", move, true);
            document.removeEventListener("mouseup", finish, true);
            view.removeEventListener("blur", finish);
            finishDrag.current = null;
        };
        const move = current => {
            if (current.buttons === 0) {
                finish();
                return;
            }
            current.preventDefault();
            current.stopPropagation();
            place(view, node.getBoundingClientRect(), current.clientX - offsetX, current.clientY - offsetY);
        };
        document.addEventListener("mousemove", move, true);
        document.addEventListener("mouseup", finish, true);
        view.addEventListener("blur", finish);
        finishDrag.current = finish;
        event.preventDefault();
        event.stopPropagation();
    }

    return h("section", {
        ref: panel, "aria-label": label, onMouseDown: stop,
        style: { ...style, boxSizing: "border-box", overflow: "hidden", pointerEvents: "auto",
            ...(position ? { left: position.x + "px", top: position.y + "px", right: "auto" } : {}) }
    },
        h("div", { style: { ...oneLine, flexShrink: 0, minWidth: 0 } },
            h("strong", { title, onMouseDown: startDrag, "data-cargo-drag-handle": panelKey,
                style: { flex: "1 1 auto", minWidth: 0, overflow: "hidden", textOverflow: "ellipsis",
                    whiteSpace: "nowrap", cursor: "move", userSelect: "none", fontSize: "13rem" } }, title),
            h("button", { type: "button", onClick: close, onMouseDown: stop,
                style: { padding: "3rem 6rem", flexShrink: 0, fontSize: "12rem", whiteSpace: "nowrap",
                    color: "#edf5fb", backgroundColor: "#203c4d", border, borderRadius: "4rem",
                    ...closeStyle } }, "Close")),
        actions && h("div", { style: { ...column, flexShrink: 0 } }, actions),
        bodyKey
            ? h("div", { role: tableLabel ? "table" : undefined, "aria-label": tableLabel,
                style: { ...column, flex: fitContent ? "0 1 auto" : "1 1 0rem", minHeight: 0, gap: "3rem" } },
                tableHeader,
                h("div", { key: bodyKey, style: bodyStyle ? { ...scrollStyle, ...bodyStyle } : scrollStyle, onWheel: stop,
                    "data-cargo-scroll": bodyKey }, children))
            : h("div", { style: { ...column, minHeight: 0, overflow: "auto" } }, children),
        footer && h("div", { style: { ...column, flexShrink: 0 } }, footer));
}

function PropertySection() {
    React.useEffect(() => { run("sectionRendered", uiVersion); }, []);
    return h("div", { style: { ...oneLine, padding: "5rem 10rem" } },
        h("strong", null, "Supply Chain"),
        button(controlLabel, () => run("openSelected")));
}

function refillSummary(summary, storage) {
    if (!summary?.stockLevels) return emptyCell;
    const levels = summary.stockLevels;
    const customRefill = levels.mode === (storage ? "Tonnes" : "Cargo");
    if (!customRefill && (!storage || !summary.stockRule && !(summary.maxKg > 0)))
        return h("span", { style: { ...dim, display: "block", textAlign: "center" } }, "Vanilla");
    return h("div", { style: refillLine }, ...(storage ? refillFields : companyRefillFields).map(([key, label]) => {
        const value = storage ? (!customRefill && key !== "maxKg" ? "Vanilla" : wholeTons(summary[key]))
            : levels[key] + "%";
        return h("span", { key, style: refillCell, title: label + ": " + value }, value);
    }));
}

function StorageBuildingPanel({ state, frames }) {
    return h(BuildingPanel, { state, frames, stockToolPage: useValue(stockBinding) });
}

function BuildingPanel({ state, frames, stockToolPage }) {
    const [page, setPage] = React.useState("overview");
    const [editResources, setEditResources] = React.useState(null);
    const [selection, setSelection] = React.useState({ trade: [], inventory: [] });
    const [sorts, setSorts] = React.useState({});
    const [operation, setOperation] = React.useState(0);
    const activeStockTool = React.useRef(false);
    React.useEffect(() => () => {
        if (activeStockTool.current) trigger(stockGroup, "cancel");
    }, []);
    const storage = isStorage(state.role);
    const overview = state.goodsOverview;
    const inventoryPage = page === "inventory";
    const stockTools = storage && inventoryPage ? readPage(stockToolPage) : {};
    const overviewPage = page === "overview";
    const stockActionOpen = inventoryPage && operation !== 0;
    const showResourceRows = !editResources && !stockActionOpen;
    const selectable = !overviewPage && showResourceRows;
    const editableGoods = state.ownGoods.filter(goods => goods !== "Garbage");
    const checkedGoods = selection[page] ?? [];
    const marked = editableGoods.filter(goods => checkedGoods.includes(goods));
    const sort = sorts[page] ?? { column: "resource", descending: false };
    const columns = inventoryPage ? (storage ? cargoInventoryColumns : companyInventoryColumns)
        : overviewPage ? (storage ? cargoColumns : companyColumns) : tradeColumns;
    const details = showResourceRows ? new Map((overview ?? []).map(item => [item.goods, item])) : null;
    const stock = new Map(inventoryPage && Array.isArray(state.inventory)
        ? state.inventory.map(item => [item.goods, item.kilograms]) : []);
    const goods = showResourceRows ? editableGoods.map(goods => ({ goods, summary: details.get(goods) }))
        .sort((left, right) => compareOverviewRows(left, right, sort, storage)) : [];

    function closeStockTool() {
        if (!operation) return;
        activeStockTool.current = false;
        trigger(stockGroup, "cancel");
        setOperation(0);
    }

    function openStockTool(action) {
        leaveEditor();
        activeStockTool.current = true;
        trigger(stockGroup, "source", state.id);
        setOperation(action);
    }

    function leaveEditor() {
        if (state.pick) run("pick", "");
        setEditResources(null);
    }

    function choosePage(next) {
        closeStockTool();
        leaveEditor();
        setPage(next);
    }

    function editGoods(resources) {
        if (!resources.length) return;
        closeStockTool();
        if (state.pick) run("pick", "");
        setEditResources(resources);
        if (state.goods !== resources[0]) run("goods", resources[0]);
    }

    function toggleGoods(goods) {
        setSelection(previous => {
            const current = previous[page] ?? [];
            const next = current.includes(goods) ? current.filter(resource => resource !== goods) : [...current, goods];
            return { ...previous, [page]: next };
        });
    }

    function changeSort(column) {
        setSorts(previous => ({ ...previous, [page]: { column, descending: sort.column === column && !sort.descending } }));
    }

    function sortHeader({ id, label, flex }) {
        const active = sort.column === id;
        return h("div", {
            key: id, role: "columnheader", style: { ...cargoCell, flex },
            "aria-sort": active ? (sort.descending ? "descending" : "ascending") : undefined
        }, h("button", {
            type: "button", onClick: () => changeSort(id), onMouseDown: stop,
            title: "Sort by " + label.toLowerCase(),
            style: { width: "100%", padding: "3rem", textAlign: id === "refill" ? "center" : "left", color: "#edf5fb",
                backgroundColor: "#203c4d", border, borderRadius: "3rem", fontSize: "11rem", fontWeight: "bold",
                ...(active ? selectedStyle : {}) }
        }, label, h("span", { "aria-hidden": true }, active ? (sort.descending ? " ↓" : " ↑") : " ↕")),
        id === "refill" && h("div", { style: { ...refillLine, paddingTop: "3rem" } },
            ...(storage ? refillFields : companyRefillFields).map(([key, title]) =>
                h("span", { key, style: refillCell }, title))));
    }

    function resourceRow({ goods, summary }, index) {
        const currentStock = inventoryPage && Array.isArray(state.inventory) ? stock.get(goods) ?? 0 : null;
        const resource = selectable ? h("div", { style: { ...oneLine, gap: "4rem", justifyContent: "flex-start" } },
            resourceCheckbox(goods, marked.includes(goods), () => toggleGoods(goods)),
            button(recipeLabel(goods), () => editGoods([goods]), { compact: true,
                title: currentStock == null ? undefined : "In stock: " + tons(currentStock) + " t" }))
            : h("strong", null, recipeLabel(goods));
        const values = { resource, buy: tradeSummary(summary, "buy"), sell: tradeSummary(summary, "sell") };
        if (inventoryPage || overviewPage) values.refill = refillSummary(summary, storage);
        if (inventoryPage) {
            const minimum = summary?.stockLevels?.minOrderKg;
            values.minimum = h("span", { title: minimum == null ? undefined : tons(minimum) + " t" },
                wholeTons(minimum > 0 || summary?.stockRule || summary?.stockLevels?.local ? minimum : null));
        }
        return h("div", { key: goods, role: "row", style: { ...cargoRow, padding: "2rem 0",
            borderBottom: "1rem solid #2d495a", backgroundColor: marked.includes(goods) ? "#22495d" : index % 2 ? "#15303f" : "transparent" } },
            ...columns.map(({ id, flex }) => h("div", { key: id, role: "cell", style: { ...cargoCell, flex } }, values[id])));
    }

    const navigation = h(React.Fragment, null,
        h("span", { style: dim }, [state.address || state.district, roles[state.role]].filter(Boolean).join(" · ")),
        h("nav", { "aria-label": "Supply Control pages", style: list },
            ...[["overview", "Overview"], ["trade", "Trade"], ["inventory", "Inventory"]].map(([key, label]) =>
                button(label, () => choosePage(key), { active: page === key, pressed: page === key }))),
        storage && inventoryPage && !editResources && h("div", { style: list },
            button("Refresh stock", () => run("refreshStock")),
            stockTools.version && button("Empty stock", () => openStockTool(2), { active: operation === 2 }),
            stockTools.version && button("Move stock", () => openStockTool(1), { active: operation === 1 }),
            stockTools.version && button("Freight bookings", () => openStockTool(3), { active: operation === 3 })),
        selectable && h("div", { style: { ...list, alignItems: "center" } },
            button("Select all", () => setSelection(previous => ({ ...previous, [page]: editableGoods })),
                { disabled: !editableGoods.length || marked.length === editableGoods.length }),
            button("Deselect all", () => setSelection(previous => ({ ...previous, [page]: [] })), { disabled: !marked.length }),
            button(inventoryPage ? "Edit inventory rules" : "Edit trade rules", () => editGoods(marked),
                { active: marked.length > 0, disabled: !marked.length }),
            h("span", { style: dim }, marked.length + " selected")),
        overviewPage && h("span", { style: dim }, "Read only"));
    const editorReady = editResources?.[0] === state.goods && state.ruleReady;
    const editor = inventoryPage ? (storage ? InventoryRuleEditor : CompanyInventoryRuleEditor) : TradeRuleEditor;
    const table = showResourceRows && goods.length > 0;
    return h(PanelFrame, { frames, panelKey: "building", title: controlLabel + " · " + state.name,
        label: controlLabel, style: { ...panelStyle, right: "26vw", width: "640rem", maxWidth: "72vw", fontSize: "12rem" },
        fitContent: true, close: () => { closeStockTool(); run("close"); }, actions: navigation,
        bodyKey: page + "|" + operation + "|" + (editResources ? editResources.join(",") : "list"),
        tableLabel: table ? (inventoryPage ? "Inventory" : overviewPage ? "Overview" :
            storage ? "Terminal trade rules" : "Building trade rules") : undefined,
        tableHeader: table && h("div", { role: "row", style: { ...cargoRow, flexShrink: 0, alignItems: "flex-start" } }, ...columns.map(sortHeader)) },
        !state.applied && h("span", { style: dim }, "The trade filter is off for this building."),
        !editResources && state.note && h("span", { role: "status", style: dim }, state.note),
        editResources && (editorReady
            ? h(editor, {
                key: JSON.stringify([state.goods, state.revision, editResources]), state, resourceOverview: overview,
                back: leaveEditor, resources: editResources })
            : h(React.Fragment, null, button("Back to resources", leaveEditor),
                h("span", { style: dim }, "Loading resource rules…"))),
        stockActionOpen && h(operation === 3 ? FreightBookings : StockAction, {
            key: state.id + "|" + operation, action: operation, owner: state.id, state: stockTools, closeStockTool
        }),
        table && h("div", { role: "rowgroup", style: cargoList }, ...goods.map(resourceRow),
            inventoryPage && state.inventory && h("span", { style: dim, title: tons(stock.get("Garbage") ?? 0) + " t" },
                "Garbage · " + wholeTons(stock.get("Garbage") ?? 0) + " t")),
        showResourceRows && !goods.length && h("span", { style: dim },
            state.role === "Cargo" ? "This terminal has no tradable resources." : "This building has no tradable resources."),
        page === "trade" && showResourceRows && h(BuildingReset, { key: state.revision, state }));
}

function BookingRows({ owner, state, resource, blocked = false }) {
    const [marked, setMarked] = React.useState("");
    const current = state.sourceId === owner;
    const ready = current && (blocked ? state.bookingBlocked : state.bookingReady && state.bookingResource === resource);
    const rows = ready && Array.isArray(state.bookingRows) ? state.bookingRows : [];
    const picked = rows.find(row => row.id === marked && row.canRemove);
    const review = picked && state.token && state.preview?.operation === 3 && state.preview.bookingId === picked.id
        ? state.preview : null;
    const showResource = !resource || blocked;
    return h("div", { style: { ...box, gap: "4rem" } },
        blocked && h("strong", null, "Bookings affecting this stock change"),
        ready && rows.length === 0 && h("span", { style: dim }, blocked
            ? "No matching bookings. Preview the stock change again."
            : "No freight bookings."),
        rows.length > 0 && h("div", { role: "table", "aria-label": blocked
            ? "Bookings affecting this stock change" : "Freight bookings" },
            h("div", { role: "row", style: { ...bookingLine, fontWeight: "bold" } },
                h("span", { role: "columnheader", style: { flex: "0 0 19rem" }, "aria-label": "Select" }),
                h("span", { role: "columnheader", style: bookingDirection }, "IN/OUT"),
                h("span", { role: "columnheader", style: bookingTerminal }, "From / To"),
                h("span", { role: "columnheader", style: bookingVolume }, "Tonnes")),
            h("div", { role: "rowgroup", style: { maxHeight: "168rem", overflowY: "auto" }, onWheel: stop },
                ...rows.map(row => {
                    const checked = marked === row.id && row.canRemove;
                    const details = [blocked && row.endpoint, showResource && row.resource && recipeLabel(row.resource),
                        !row.canRemove && row.status].filter(Boolean).join(" · ");
                    return h("div", { key: row.id, role: "row", style: { ...bookingLine,
                        borderBottom: border, ...(checked ? selectedStyle : {}) } },
                        h("button", { type: "button", role: "checkbox", "aria-checked": Boolean(checked),
                            "aria-label": `${row.direction} ${row.terminal} ${tons(row.amount)} tonnes`,
                            title: row.status, disabled: Boolean(review) || !row.canRemove,
                            onClick: () => setMarked(checked ? "" : row.id), onMouseDown: stop,
                            style: { flex: "0 0 19rem", height: "19rem", padding: 0, color: "#edf5fb",
                                backgroundColor: checked ? "#197342" : "#203c4d", border, borderRadius: "3rem" } },
                            checked ? "✓" : ""),
                        h("span", { role: "cell", style: bookingDirection }, row.direction),
                        h("div", { role: "cell", style: bookingTerminal, title: details ? row.terminal + " · " + details : row.terminal },
                            row.terminal, details && h("span", { style: dim }, " · " + details)),
                        h("span", { role: "cell", style: bookingVolume }, tons(row.amount) + " t"));
                }))),
        review ? h("div", { style: { ...list, alignItems: "center" } },
            h("span", null, `Remove ${tons(review.releaseKg)} t ${picked.direction === "IN" ? "from" : "to"} ${picked.terminal}?`),
            review.retainedKg > 0 && h("span", { style: dim }, `${tons(review.retainedKg)} t stays booked.`),
            button("Confirm removal", () => {
                trigger(stockGroup, "apply", state.token);
                setMarked("");
            }),
            button("Cancel", () => trigger(stockGroup, "cancel")))
            : rows.length > 0 && h("div", { style: { ...list, justifyContent: "flex-end" } },
                button("Remove booking", () => trigger(stockGroup, "previewBooking", JSON.stringify({
                    source: owner, resource: picked.resource, id: picked.id
                })), { disabled: !picked })));
}

function FreightBookings({ owner, state, closeStockTool }) {
    const [resource, setResource] = React.useState("");
    const [resourceMenu, setResourceMenu] = React.useState(false);
    const correctSource = state.sourceId === owner;
    const goods = correctSource ? policyList(state.bookingGoods) : [];
    const selected = goods.includes(resource) ? resource : "";
    const reviewing = state.preview?.operation === 3;
    const refresh = () => trigger(stockGroup, "bookings", JSON.stringify({ source: owner, resource: selected }));

    React.useEffect(() => {
        if (correctSource) refresh();
    }, [owner, selected, correctSource]);

    function chooseGoods(item) {
        setResource(item);
        setResourceMenu(false);
    }

    return h("div", { style: column, role: "group", "aria-label": "Freight bookings" },
        h("div", { style: oneLine },
            h("strong", null, "Freight bookings"), button("Close action", closeStockTool)),
        !correctSource && h("span", { style: dim }, "Pause the game to inspect freight bookings."),
        !correctSource && button("Set source", () => trigger(stockGroup, "source", owner)),
        correctSource && h("div", { style: oneLine },
            button((selected ? recipeLabel(selected) : "All resources") + " ▾",
                () => setResourceMenu(!resourceMenu), { disabled: !goods.length || reviewing, pressed: resourceMenu }),
            button("Refresh bookings", refresh, { disabled: reviewing })),
        correctSource && resourceMenu && !reviewing && h("div", { style: list },
            button("All resources", () => chooseGoods("")),
            ...goods.map(item => button(recipeLabel(item), () => chooseGoods(item), { key: item }))),
        correctSource && h(BookingRows, { key: selected, owner, state, resource: selected }),
        state.message && state.message !== "Source selected." && h("span", { role: "status", style: dim }, state.message));
}

function StockAction({ action, owner, state, closeStockTool }) {
    const [resource, setResource] = React.useState("");
    const [resourceMenu, setResourceMenu] = React.useState(false);
    const [quantity, setQuantity] = React.useState("");
    const [submitted, setSubmitted] = React.useState(null);
    const isMove = action === 1;
    const actionLabel = isMove ? "Move stock" : "Empty stock";
    const correctSource = state.sourceId === owner;
    const pickingDestination = correctSource && Boolean(state.pickingDestination);
    const goods = correctSource ? policyList(isMove ? state.directGoods : state.emptyGoods) : [];
    const selected = goods.includes(resource) || (goods.length > 0 && isMove && resource === "ALL") ? resource : goods[0];
    const amount = selected !== "ALL" && quantity.trim() ? kilograms(quantity) : 0;
    const preview = correctSource && state.preview?.operation === action ? state.preview : null;
    const checkingBooking = correctSource && state.preview?.operation === 3;
    const blocked = correctSource && state.bookingBlocked && submitted && submitted.resource === selected &&
        submitted.kilograms === amount && submitted.destination === state.destination;

    return h("div", { style: box, role: "group", "aria-label": actionLabel },
        h("div", { style: oneLine }, h("strong", null, actionLabel),
            button("Close action", closeStockTool)),
        !correctSource && h("span", { style: dim }, "Pause the game to select stock endpoints and make changes."),
        correctSource && isMove && h("span", { style: dim }, "Moves stock directly between inventories."),
        !correctSource && button("Set source", () => trigger(stockGroup, "source", owner)),
        isMove && correctSource && h("div", { style: oneLine },
            h("span", null, pickingDestination ? "Click a cargo terminal or warehouse on the map."
                : state.destination || "No destination selected."),
            button(pickingDestination ? "Cancel selection" : "Set destination",
                () => trigger(stockGroup, "pickDestination"), { active: pickingDestination,
                    pressed: pickingDestination, disabled: Boolean(preview) || checkingBooking })),
        correctSource && h("div", { style: oneLine },
            h("span", null, selected === "ALL" ? "All unbooked resources" : selected ? recipeLabel(selected) : "No resource in stock"),
            button("Choose resource", () => setResourceMenu(!resourceMenu),
                { disabled: !selected || Boolean(preview) || checkingBooking, active: resourceMenu, pressed: resourceMenu })),
        correctSource && resourceMenu && !preview && !checkingBooking && h("div", { style: list },
            isMove && button("All unbooked resources", () => { setResource("ALL"); setResourceMenu(false); }),
            goods.map(item => button(recipeLabel(item), () => { setResource(item); setResourceMenu(false); }, { key: item }))),
        selected && selected !== "ALL" && !preview && !checkingBooking && h("label", { style: { ...oneLine, justifyContent: "flex-start" } },
            h("span", null, "Quantity"),
            h("input", { type: "text", inputMode: "decimal", style: inputStyle, onMouseDown: stop,
                value: quantity, placeholder: "All unbooked", onChange: event => setQuantity(event.target.value) }),
            h("span", { style: dim }, "t")),
        selected && !preview && !checkingBooking && button("Preview stock change", () => {
            setSubmitted({ resource: selected, kilograms: amount, destination: state.destination });
            trigger(stockGroup, "preview", JSON.stringify({
                operation: action, resource: selected, kilograms: amount, source: owner
            }));
        }, { disabled: amount === null || (isMove && (!state.destination || pickingDestination)) }),
        preview && h(React.Fragment, null,
            (preview.rows ?? []).map(item => h("span", { key: item.resource },
                recipeLabel(item.resource) + " · " + tons(item.amount) + " t · " + tons(item.protected) + " t protected")),
            h("div", { style: list },
                button(isMove ? "Confirm move" : "Confirm empty", () => {
                    trigger(stockGroup, "apply", state.token);
                    run("refreshStock");
                }, { disabled: !state.token || (isMove && preview.mode && preview.mode !== "Direct") }),
                button("Cancel preview", () => trigger(stockGroup, "cancel")))),
        state.message && (!state.bookingBlocked || blocked) && h("span", { role: "status", style: dim }, state.message),
        blocked && h(BookingRows, { owner, state, resource: selected, blocked: true }));
}

function BuildingReset({ state }) {
    const [confirming, setConfirming] = React.useState(false);
    const initialRequest = { owner: state.id, goods: state.goods, revision: state.revision };
    return confirming ? h("div", { style: box, role: "group", "aria-label": "Reset building rules" },
        h("span", null, "Reset every Supply Control rule at " + state.name + "?"),
        h("div", { style: list },
            button("Cancel", () => setConfirming(false)),
            button("Reset building rules", () => {
                setConfirming(false);
                run("clearBuilding", JSON.stringify(initialRequest));
            }))) : h("div", { style: list }, button("Reset building rules…", () => setConfirming(true)));
}

function PartnerRuleWarnings({ state, draft, hidden }) {
    const response = readPage(useValue(partnerWarningsBinding));
    const partners = side => [1, 2, 5, 6].includes(draft[side + "Mode"])
        ? draft[side + "Partners"].map(partner => partner.id).filter(id => id && !id.startsWith("~")) : [];
    const buy = partners("buy");
    const sell = partners("sell");
    const request = !hidden && (buy.length || sell.length) ? JSON.stringify({ owner: state.id,
        goods: state.goods, revision: state.revision, worldSequence: state.worldSequence, buy, sell }) : "";
    React.useEffect(() => {
        if (request) run("partnerWarnings", request);
    }, [request]);

    if (!request || response.request !== request || !response.warnings?.length) return null;
    const resource = recipeLabel(state.goods);
    return h("div", { role: "status", style: { ...column, gap: "3rem", color: "#f6d08b", maxHeight: "100rem",
        overflow: "auto", fontSize: "12rem" }, onWheel: stop }, response.warnings.map(warning => {
        const sellRule = warning.side === "sell";
        const side = sellRule ? "Sell" : "Buy";
        const counterpart = sellRule ? "this buyer" : "this supplier";
        const ruleToEdit = warning.policyDistrict
            ? "the " + side + " rule in " + warning.policyDistrict + "’s District policy"
            : warning.name + "’s " + side + " rule";
        const restriction = warning.onlyPartner
            ? warning.name + (sellRule ? " sells " : " buys ") + resource + (sellRule ? " only to " : " only from ") + warning.onlyPartner
            : warning.name + "’s " + side + " rule " + (warning.reason === "blocked"
                ? (sellRule ? "blocks selling " : "blocks buying ") + resource
                : "excludes " + (warning.excludedDistrict || counterpart) + " for " + resource);
        return h("span", { key: warning.side + "|" + warning.id }, restriction + ". Edit " + ruleToEdit + " to allow " + counterpart + ".");
    }));
}

const inventoryRuleFields = [
    { key: "minKg", label: "Start", short: "Start", help: "Refill below this level." },
    { key: "targetKg", label: "Target", short: "Target", help: "Refill to this level." },
    { key: "maxKg", label: "Max", short: "Max", help: "Limit for new incoming bookings." },
    { key: "sellStartKg", label: "Sell threshold", short: "Sell threshold", help: "0 = no extra sell threshold" },
    { key: "reserveKg", label: "Protected reserve", short: "Reserve", help: "0 = no reserve" },
    { key: "minOrderKg", label: "Minimum order batch", short: "Min. batch", help: "0 = no extra minimum" },
    { key: "maxOrderKg", label: "Maximum order batch", short: "Max. batch",
        help: "0 = use the Options limit. A lower local limit takes priority." }
];
const requiredInventoryFields = inventoryRuleFields.slice(0, 3);
const optionalInventoryFields = inventoryRuleFields.slice(3);
let copiedInventoryRule = null;

function inventoryRuleInput(fields) {
    return Object.fromEntries(inventoryRuleFields.map(({ key }) => [key, tons(fields[key])]));
}

function inventoryEditDraft(rows) {
    if (rows.length === 1 && rows[0].stockRule) return inventoryRuleInput(rows[0].stockRule);
    if (rows.every(row => !row.stockRule)) return Object.fromEntries(optionalInventoryFields.map(({ key }) => [key, "0"]));
    return {};
}

function reviewInventoryChanges(rows, draft) {
    const newRules = rows.some(row => !row.stockRule);
    const missing = newRules ? requiredInventoryFields.filter(({ key }) => !String(draft[key] ?? "").trim()) : [];
    if (missing.length) {
        return { invalid: missing.map(({ key }) => key),
            message: "Enter " + missing.map(({ label }) => label).join(", ") + " to continue. Rule not saved." };
    }

    const patch = {};
    for (const { key, label } of inventoryRuleFields) {
        const input = String(draft[key] ?? "").trim();
        if (!input) continue;
        const value = kilograms(input);
        if (value == null) return { invalid: [key], message: "Enter " + label + " in tonnes with up to three decimal places." };
        if (rows.some(row => !row.stockRule || row.stockRule[key] !== value)) patch[key] = value;
    }

    if (!Object.keys(patch).length) return { invalid: [], message: "No inventory changes to review." };
    const has = key => patch[key] !== undefined;
    for (const { goods, stockRule } of rows) {
        const values = { ...stockRule, ...patch };
        const { minKg, targetKg, maxKg, sellStartKg, reserveKg, minOrderKg, maxOrderKg } = values;
        const label = recipeLabel(goods) + " · ";
        if ((has("minKg") || has("targetKg")) && minKg > targetKg) {
            return { invalid: ["minKg", "targetKg"], message: label + "Target must be at least Start." };
        }
        if ((has("maxKg") || has("targetKg") || has("sellStartKg") || has("reserveKg")) && maxKg > 0) {
            if (maxKg < targetKg) return { invalid: ["maxKg", "targetKg"], message: label + "Max must be at least Target." };
            if (maxKg < sellStartKg) return { invalid: ["maxKg", "sellStartKg"], message: label + "Max must be at least the sell threshold." };
            if (maxKg < reserveKg) return { invalid: ["maxKg", "reserveKg"], message: label + "Max must be at least the protected reserve." };
        }
        if ((has("minOrderKg") || has("maxOrderKg")) && maxOrderKg > 0 && maxOrderKg < minOrderKg) {
            return { invalid: ["minOrderKg", "maxOrderKg"], message: label + "Maximum order batch must be at least minimum order batch." };
        }
    }

    const changes = rows.flatMap(({ goods, stockRule }) => inventoryRuleFields
        .filter(({ key }) => has(key) && stockRule?.[key] !== patch[key])
        .map(({ key, label }) => ({ goods, key, label, before: stockRule?.[key], after: patch[key] })));
    return { patch, changes };
}

const inventoryRuleTable = { display: "table", width: "100%", fontSize: "11rem", tableLayout: "auto" };
const inventoryRuleCell = { textAlign: "left", padding: "3rem 4rem", whiteSpace: "normal" };
const inventoryRuleHeader = { ...inventoryRuleCell, ...dim, backgroundColor: "#203c4d" };

function inventoryCurrentValues(rows) {
    return h("div", { style: { ...box, gap: "4rem", overflowX: "auto" }, onWheel: stop },
        h("strong", null, "Current values (t)"),
        h("table", { style: inventoryRuleTable, "aria-label": "Current inventory values" },
            h("thead", null, h("tr", null,
                h("th", { style: inventoryRuleHeader }, "Resource"),
                ...inventoryRuleFields.map(({ key, short }) => h("th", { key, style: inventoryRuleHeader }, short)))),
            h("tbody", null, ...rows.map(({ goods, stockRule }) => h("tr", { key: goods },
                h("th", { scope: "row", style: inventoryRuleCell }, recipeLabel(goods)),
                ...inventoryRuleFields.map(({ key }) => h("td", { key, style: inventoryRuleCell },
                    stockRule ? tons(stockRule[key]) : "—")))))));
}

function InventoryRuleEditor({ state, resources, resourceOverview, back }) {
    const currentRules = new Map((resourceOverview ?? []).map(item => [item.goods, item.stockRule]));
    const rows = resources.map(goods => ({ goods, stockRule: currentRules.get(goods) }));
    const single = resources.length === 1;
    const newRules = rows.some(row => !row.stockRule);
    const existing = single ? rows[0].stockRule : null;
    const planning = state.rule?.stockLevels?.mode;
    const [draft, setDraft] = React.useState(() => inventoryEditDraft(rows));
    const [check, setCheck] = React.useState(null);
    const [copyReview, setCopyReview] = React.useState(false);
    const [notice, setNotice] = React.useState("");
    const copied = copiedInventoryRule?.worldSequence === state.worldSequence ? copiedInventoryRule : null;
    const invalid = check?.invalid ?? [];
    const reviewing = Boolean(check?.patch);

    function save() {
        run("saveScoped", JSON.stringify({ owner: state.id, revision: state.revision,
            worldSequence: state.worldSequence, goods: resources, scope: "inventory", patch: check.patch }));
        setCheck(null);
    }

    function stockField(field, required) {
        const { key, label, help } = field;
        const error = invalid.includes(key);
        return h("label", { key, style: { ...list, alignItems: "center", gap: "6rem" } },
            h("strong", { style: { minWidth: "147rem", fontSize: "12rem" } }, label),
            h("input", { type: "text", inputMode: "decimal", value: draft[key] ?? "", onMouseDown: stop,
                "aria-label": label + " (t)", "aria-required": required || undefined, "aria-invalid": error || undefined,
                style: { ...inputStyle, fontSize: "12rem", ...(error ? { borderColor: "#f6d08b" } : {}) },
                onChange: event => { const value = event.target.value; setDraft(current => ({ ...current, [key]: value })); setCheck(null); } }),
            h("span", { style: { ...dim, fontSize: "11rem" } }, "t"),
            h("span", { style: { ...dim, flex: "1 1 124rem", fontSize: "11rem", ...(error ? { color: "#f6d08b" } : {}) } },
                help, required && " Required."));
    }

    return h(React.Fragment, null,
        h("div", { style: oneLine },
            h("div", { style: { ...column, gap: "2rem" } },
                h("strong", null, resources.map(recipeLabel).join(" · ")),
                h("span", { style: dim }, !single ? `${resources.length} resources selected` : existing
                    ? "Stock rule" : "New local stock rule" + (planning === "Vanilla" ? " · current planning: Vanilla" : ""))),
            button("Back to resources", back, { compact: true })),
        (check?.message || notice || state.note) && h("span", { role: "status", style: { color: "#f6d08b" } },
            check?.message || notice || state.note),
        reviewing ? h("div", { style: box, role: "group", "aria-label": "Review inventory changes" },
            h("strong", null, "Review changes"),
            h("table", { style: inventoryRuleTable },
                h("thead", null, h("tr", null, ...["Resource", "Stock field", "Before (t)", "After (t)"].map(label =>
                    h("th", { key: label, style: inventoryRuleHeader }, label)))),
                h("tbody", null, ...check.changes.map(({ goods, key, label, before, after }) =>
                    h("tr", { key: `${goods}|${key}` }, ...[recipeLabel(goods), label, before == null ? "—" : tons(before), tons(after)]
                        .map((value, index) => h("td", { key: index, style: inventoryRuleCell }, value)))))),
            h("div", { style: oneLine }, h("span", { style: dim }, "Saves inventory rules only"),
                h("div", { style: list }, button("Back to editing", () => setCheck(null)),
                    button("Save inventory rules", save, { active: true })))) :
        copyReview ? h("div", { style: box, role: "group", "aria-label": "Review inventory copy" },
            h("strong", null, "Stock fields to copy"), inventoryCurrentValues(rows),
            h("div", { style: list }, button("Back to editing", () => setCopyReview(false)),
                button("Copy inventory rules", () => {
                    copiedInventoryRule = { worldSequence: state.worldSequence, values: existing };
                    setCopyReview(false);
                    setNotice("Inventory rules copied.");
                }, { active: true }))) : h(React.Fragment, null,
            !single && inventoryCurrentValues(rows),
            h("div", { style: { ...box, gap: "5rem" } },
                h("div", { style: oneLine }, h("strong", null, newRules ? "Required stock levels" : "Stock levels"),
                    !single && h("span", { style: { ...dim, fontSize: "11rem" } }, "Blank fields keep each resource’s value")),
                ...requiredInventoryFields.map(field => stockField(field, newRules)),
                h("strong", { style: { marginTop: "3rem" } }, "Optional limits"),
                ...optionalInventoryFields.map(field => stockField(field, false))),
            h("div", { style: oneLine },
                h("span", { style: dim }, "Saves inventory rules only"),
                h("div", { style: list },
                    existing && button("Copy inventory rules", () => { setCheck(null); setCopyReview(true); }),
                    copied && button("Paste inventory rules", () => {
                        setDraft(inventoryRuleInput(copied.values)); setCheck(null);
                        setNotice("Review the pasted inventory values before saving.");
                    }),
                    button(reviewSaveLabel, () => { setNotice(""); setCheck(reviewInventoryChanges(rows, draft)); },
                        { active: true })))));
}

function CompanyInventoryRuleEditor({ state, resources, resourceOverview, back }) {
    const details = new Map((resourceOverview ?? []).map(item => [item.goods, item.stockLevels]));
    const rows = resources.map(goods => ({ goods,
        levels: details.get(goods) ?? (goods === state.goods ? state.rule?.stockLevels : null) }));
    const single = rows.length === 1;
    const percentages = rows.every(({ levels }) => levels?.mode === "Cargo");
    const fields = percentages ? stockFields : stockFields.filter(([key]) => key === "minOrderKg");
    const [draft, setDraft] = React.useState({});
    const [check, setCheck] = React.useState(null);
    const format = (value, unit) => value == null ? emptyCell : unit === "%" ? value + "%" : tons(value) + " t";

    function review(reset) {
        const values = {};
        const changes = [];
        if (reset) {
            for (const { goods, levels } of rows)
                if (levels?.local) changes.push({ goods, key: "options", label: "Stock planning", before: "Local", after: "Options" });
        } else {
            for (const [key, label, unit] of fields) {
                const input = draft[key]?.trim();
                if (!input) continue;
                const value = unit === "%" ? percent(input) : kilograms(input);
                if (value == null || key === "targetPercent" && value < 1 || key === "minOrderKg" && value > 1_000_000) {
                    setCheck({ message: unit === "%" ? "Enter " + label + " as a whole percentage." :
                        "Enter the minimum order in tonnes from 0 to 1,000." });
                    return;
                }
                values[key] = value;
            }
            if (values.minPercent != null || values.targetPercent != null) {
                const invalid = rows.find(({ levels }) => (values.minPercent ?? levels.minPercent) >
                    (values.targetPercent ?? levels.targetPercent));
                if (invalid) {
                    setCheck({ message: recipeLabel(invalid.goods) + " · Refill target must be at least the order threshold." });
                    return;
                }
            }
            for (const { goods, levels } of rows)
                for (const [key, label, unit] of fields)
                    if (values[key] != null) changes.push({ goods, key, label,
                        before: format(levels?.[key], unit), after: format(values[key], unit) });
        }
        setCheck(changes.length ? { changes, values } : { message: "No inventory changes to review." });
    }

    function save() {
        run("saveScoped", JSON.stringify({ owner: state.id, revision: state.revision,
            worldSequence: state.worldSequence, goods: resources, scope: "inventory",
            patch: { stockOverride: check.values } }));
        setCheck(null);
    }

    return h(React.Fragment, null,
        h("div", { style: oneLine },
            h("strong", null, resources.map(recipeLabel).join(" · ")),
            button("Back to resources", back, { compact: true })),
        (check?.message || state.note) && h("span", { role: "status", style: { color: "#f6d08b" } },
            check?.message || state.note),
        check?.changes ? h("div", { style: box, role: "group", "aria-label": "Review inventory changes" },
            h("strong", null, "Review changes"),
            ...check.changes.map(({ goods, key, label, before, after }) => h("span", { key: goods + "|" + key },
                recipeLabel(goods) + " · " + label + " · " + before + " → " + after)),
            h("div", { style: list },
                button("Back to editing", () => setCheck(null)),
                button("Save inventory rules", save, { active: true }))) :
            h("div", { style: box },
                single ? h("div", { style: oneLine }, h("strong", null, "Stock levels"), levelsText(rows[0].levels)) :
                    h("div", { style: column }, ...rows.map(({ goods, levels }) =>
                        h("span", { key: goods }, recipeLabel(goods) + " · " + levelsText(levels) +
                            " · Min. order " + format(levels?.minOrderKg, "t")))),
                ...fields.map(([key, label, unit]) => {
                    const value = rows[0].levels?.[key];
                    return h("label", { key, style: { ...list, alignItems: "center", gap: "6rem" } },
                        h("strong", { style: { minWidth: "147rem", fontSize: "12rem" } }, label),
                        h("input", { type: "text", inputMode: unit === "%" ? "numeric" : "decimal",
                            value: draft[key] ?? (single && value != null ? String(unit === "%" ? value : tons(value)) : ""),
                            "aria-label": label + " (" + unit + ")", style: inputStyle, onMouseDown: stop,
                            onChange: event => {
                                const value = event.target.value;
                                setDraft(current => ({ ...current, [key]: value }));
                                setCheck(null);
                            } }),
                        h("span", { style: dim }, unit));
                }),
                h("div", { style: oneLine }, h("span", { style: dim }, "Saves inventory rules only"),
                    h("div", { style: list },
                        rows.some(({ levels }) => levels?.local) && button("Use Options", () => review(true)),
                        button(reviewSaveLabel, () => review(false), { active: true })))));
}

function TradeRuleEditor({ state, resources, resourceOverview, back }) {
    const [direction, setDirection] = React.useState("buy");
    const [draft, setDraft] = React.useState(() => makeDraft(state.rule));
    const [advanced, setAdvanced] = React.useState(false);
    const [modeOpen, setModeOpen] = React.useState(false);
    const [resetOpen, setResetOpen] = React.useState(false);
    const [pickField, setPickField] = React.useState("");
    const [visiblePartners, setVisiblePartners] = React.useState("");
    const [priorityMember, setPriorityMember] = React.useState("");
    const [notice, setNotice] = React.useState("");
    const [batchFields, setBatchFields] = React.useState({});
    const [batchPreview, setBatchPreview] = React.useState(null);
    const rule = React.useRef(state.rule);
    const batchGoods = resources.length > 1;
    const fieldPrefix = direction === "buy" ? "buy" : "sell";
    const modeField = fieldPrefix + "Mode";
    const mode = draft[modeField];
    const hasSelections = mode !== 0 && mode !== 4;

    const setField = (key, value) => {
        setDraft(previous => ({ ...previous, [key]: value }));
        setBatchFields(previous => ({ ...previous, [key]: true }));
        setBatchPreview(null);
    };
    const setSide = side => {
        setDirection(side);
        setModeOpen(false);
        setPickField("");
        setVisiblePartners("");
        setPriorityMember("");
        if (state.pick) run("pick", "");
    };

    function selectMode(next) {
        setField(modeField, next);
        setModeOpen(false);
        setPickField("");
        setVisiblePartners("");
        setPriorityMember("");
        if (state.pick) run("pick", "");
    }

    function showPartners(text, field, kind, showPriorities = true) {
        const members = draft[field];
        const picking = pickField === field;
        const expanded = !storage || visiblePartners === field || picking;
        return h("div", { style: column, key: field },
            h("div", { style: oneLine },
                storage
                    ? button(text + " (" + members.length + ")", () => {
                        if (picking) run("pick", "");
                        setPickField("");
                        setVisiblePartners(expanded ? "" : field);
                    }, { active: expanded })
                    : h("strong", null, text),
                button(picking ? "Cancel map selection" : "Select on map", () => {
                    setPickField(picking ? "" : field);
                    setVisiblePartners(field);
                    run("pick", picking ? "" : kind);
                })),
            picking && h("div", { style: box },
                h("span", { style: dim }, kind === "district"
                    ? "Click a building in the district you want to select."
                    : "Click a building on the map."),
                state.candidate && button("Add " + state.candidate.name, () => {
                    if (!members.some(member => member.id === state.candidate.id))
                        setField(field, [...members, state.candidate]);
                    setPickField("");
                    run("pick", "");
                })),
            expanded && members.length === 0 && h("span", { style: dim }, "None selected"),
            expanded && batchGoods && button("Apply this list", () => setField(field, members), {
                active: Boolean(batchFields[field])
            }),
            expanded && members.map((member, index) => {
                const memberKey = field + "|" + member.id;
                const selectingPriority = priorityMember === memberKey;
                return h("div", { key: member.id, style: column },
                    h("div", { style: oneLine },
                        button(member.name, policyClick(() => run("focusMap", JSON.stringify({
                            target: member.id, district: kind === "district",
                            owner: state.id, worldSequence: state.worldSequence
                        }))), { disabled: !member.id || member.id.startsWith("~"), key: "focus" }),
                        h("span", { style: list },
                            showPriorities && button("Priority " + member.priority,
                                () => setPriorityMember(selectingPriority ? "" : memberKey),
                                { key: "priority", active: selectingPriority }),
                            button("Remove", () => setField(field, members.filter(item => item.id !== member.id)),
                                { key: "remove" }))),
                    selectingPriority && h("div", { style: list }, ...[1, 2, 3, 4, 5].map(priority =>
                        button(String(priority), () => {
                            const adjusted = [...members];
                            adjusted[index] = { ...member, priority };
                            setField(field, adjusted);
                            setPriorityMember("");
                        }, { active: priority === member.priority }))));
            }));
    }

    function counterpartType() {
        const purchasing = direction === "buy";
        const key = purchasing ? "buySource" : "sellConsumerMode";
        if (purchasing && !rule.current?.buySource) return null;
        if (!purchasing && !storage && rule.current?.sellConsumerMode !== 2) return null;
        const choices = purchasing ? sourceChoices.filter(([choice]) => choice === 0 || choice === rule.current.buySource)
            : recipientChoices;
        const selected = purchasing ? draft[key] : draft[key] || 1;
        return h("div", { style: column },
            h("strong", null, purchasing ? "Supplier type" : "Recipient type"),
            h("div", { style: list }, ...choices.map(([value, label]) =>
                button(label, () => setField(key, value), { active: selected === value }))));
    }

    function previewBatch() {
        const patch = {};
        for (const key of tradeFields)
            if (batchFields[key]) patch[key] = draft[key];
        if (!Object.keys(patch).length) return;
        if (state.pick) run("pick", "");
        setNotice("");
        setBatchPreview(patch);
    }

    function batchValue(key, value) {
        if (key.endsWith("Mode") && key !== "sellConsumerMode") return modeLabel(value, key.slice(0, -4));
        if (key === "buySource") return sourceChoices.find(([id]) => id === (value || 0))?.[1] ?? emptyCell;
        if (key === "sellConsumerMode") return recipientChoices.find(([id]) => id === (value || 1))?.[1] ?? emptyCell;
        return (value ?? []).map(member => member.name + (member.priority ? " (" + member.priority + ")" : "")).join(", ") || "None";
    }

    function batchReview() {
        const rules = new Map((resourceOverview ?? []).map(item => [item.goods, item]));
        return h("div", { style: box, role: "group", "aria-label": "Review trade changes" },
            h("strong", null, "Review trade changes"),
            batchPreview.buyMode === 0 && h("span", { style: dim }, "Clears preferred suppliers and buying districts."),
            batchPreview.sellMode === 0 && h("span", { style: dim }, "Clears preferred customers and selling districts."),
            ...resources.map(goods => {
                const current = makeDraft(goods === state.goods ? rule.current : rules.get(goods)?.tradeRule);
                return h("div", { key: goods, style: { ...column, gap: "3rem" } },
                    h("strong", null, recipeLabel(goods)),
                    ...Object.entries(batchPreview).map(([key, value]) => h("span", { key },
                        bulkLabels[key] + " · " + batchValue(key, current[key]) + " → " + batchValue(key, value))));
            }),
            h("div", { style: list },
                button("Save trade rules", () => {
                    run("saveScoped", JSON.stringify({ owner: state.id, revision: state.revision,
                        worldSequence: state.worldSequence, scope: "trade", goods: resources, patch: batchPreview }));
                    setBatchPreview(null);
                }, { active: true }),
                button("Back to editing", () => setBatchPreview(null))),
            h("span", { style: dim }, "Saves trade rules only."));
    }

    function tradeCopyActions() {
        if (batchGoods || !rule.current) return null;
        return h("div", { style: list },
            button("Copy to buildings", () => run("buildingCopyOpen", "building|" + direction)),
            button("Copy to districts", () => run("districtCopyOpen", direction)),
            button("Copy trade settings", () => {
                const current = makeDraft(rule.current);
                copiedTradeRule = { goods: state.goods, world: state.worldSequence,
                    fields: Object.fromEntries(tradeFields.filter(key => storage || !key.includes("Denied"))
                        .map(key => [key, current[key]])) };
                setNotice("Trade settings copied.");
            }),
            copiedTradeRule?.goods === state.goods && copiedTradeRule.world === state.worldSequence &&
                button("Preview pasted trade settings", () => {
                    const fields = { ...copiedTradeRule.fields };
                    if (!allowsBuyStop && fields.buyMode === 4) delete fields.buyMode;
                    if (!storage) for (const key of lists) if (key.includes("Denied")) delete fields[key];
                    setDraft(previous => ({ ...previous, ...fields }));
                    setBatchFields(Object.fromEntries(Object.keys(fields).map(key => [key, true])));
                    setNotice("");
                    setBatchPreview(fields);
                }));
    }

    const storage = isStorage(state.role);
    const allowsBuyStop = state.role === "Cargo" && state.ownGoods.length > 1;
    const allowsStop = direction !== "buy" || allowsBuyStop;
    const showAdvanced = storage || (direction === "buy" ? Boolean(rule.current?.buySource)
        : rule.current?.sellConsumerMode === 2);
    return h(React.Fragment, null,
        h("div", { style: oneLine },
            h("strong", null, resources.map(recipeLabel).join(", ")),
            button("Back to resources", back, { compact: true })),
        (state.note || notice) && h("span", { role: "status", style: { color: "#f6d08b" } }, notice || state.note),
        batchPreview ? batchReview() : h(React.Fragment, null,
            batchGoods && h("div", { style: box },
                h("strong", null, "Edit policies for " + resources.length + " resources"),
                h("span", { style: dim }, "Starting values are from " + recipeLabel(state.goods) +
                    ". Only changed fields apply. An edited partner or district list replaces that list.")),
            h("div", { style: list },
                button("Buy", () => setSide("buy"), { active: direction === "buy" }),
                button("Sell", () => setSide("sell"), { active: direction === "sell" })),
            h("div", { style: box },
                h("div", { style: oneLine },
                    h("strong", null, direction === "buy" ? "Who can supply this resource?" : "Who can buy this resource?"),
                    button(modeLabel(mode, direction), () => setModeOpen(!modeOpen), { active: modeOpen })),
                modeOpen && h("div", { style: list }, ...modeChoices.filter(choice => choice !== 4 || allowsStop).map(choice =>
                    button(modeLabel(choice, direction), () => selectMode(choice), { active: mode === choice }))),
                mode === 5 && h("span", { style: dim }, "Wait · " + (state.partnerWaitMinutes ?? 45) + " in-game minutes"),
                hasSelections && mode !== 3 && showPartners("Trading partners", fieldPrefix + "Partners", "building"),
                hasSelections && mode !== 2 && showPartners("Districts", fieldPrefix + "Districts", "district"),
                h(PartnerRuleWarnings, { state, draft, hidden: Boolean(batchGoods) })),
            showAdvanced && button(advanced ? "Hide advanced" : "Advanced", () => {
                if (advanced && pickField.includes("Denied")) {
                    run("pick", "");
                    setPickField("");
                }
                setAdvanced(!advanced);
            }, { active: advanced }),
            advanced && showAdvanced && mode !== 4 && h("div", { style: box },
                counterpartType(),
                storage && showPartners(direction === "buy" ? "Do not buy from these suppliers" : "Excluded customers",
                    fieldPrefix + "DeniedPartners", "building", false),
                storage && showPartners("Excluded districts", fieldPrefix + "DeniedDistricts", "district", false)),
            h("div", { style: oneLine }, h("span", { style: dim }, "Saves trade rules only."),
                button(reviewSaveLabel, previewBatch, { active: true, disabled: !Object.keys(batchFields).length })),
            tradeCopyActions(),
            !storage && !batchGoods && rule.current && button("Reset resource rules…", () => setResetOpen(!resetOpen)),
            resetOpen && h("div", { style: box },
                h("span", null, "Reset trade and inventory rules for " + recipeLabel(state.goods) + " at " + state.name + "?"),
                h("div", { style: list },
                    button("Cancel", () => setResetOpen(false)),
                    button("Reset resource rules", () => {
                        setResetOpen(false);
                        run("clear", JSON.stringify({ owner: state.id, goods: state.goods, revision: state.revision }));
                    })))));
}

function Choice({ label, value, update, entries }) {
    const [open, setOpen] = React.useState(false);
    const current = entries.find(([item]) => item === value);
    return h("div", { style: column, role: "group", "aria-label": label },
        button(current ? label + " · " + current[1] : label, policyClick(() => setOpen(!open)),
            { disabled: !entries.length, active: open, pressed: open }),
        open && h("div", { style: { ...list, maxHeight: "160rem", overflow: "auto" }, onWheel: stop },
            entries.map(([item, description]) => button(description, policyClick(() => {
                update(item);
                setOpen(false);
            }), { key: item, active: item === value, pressed: item === value }))));
}

const copyAssetKey = /(?:^|\s)Assets\.NAME(?=\[|\.|\s|$)/i;
const copyIdentityText = { minWidth: 0, whiteSpace: "normal", overflowWrap: "break-word" };
const copyIdentityName = { ...copyIdentityText, fontSize: "12rem", fontWeight: 600, flex: "1.15 1 0rem" };
const copyIdentityAddress = { ...copyIdentityText, ...dim, fontSize: "11rem", flex: "1 1 0rem" };
const copyActionRow = { ...list, justifyContent: "flex-end" };
const copyTargetActions = { ...copyActionRow, flexShrink: 0 };
const copyBox = { ...box, gap: "4rem", padding: "6rem" };
const copyResultBox = { ...box, backgroundColor: "#18394d", borderColor: "#75a1bb" };
const copyTargetPreviewBox = { ...copyResultBox, gap: "4rem", padding: "6rem" };
const copyInputStyle = { ...inputStyle, width: "100%", boxSizing: "border-box" };
const copyRow = { ...oneLine, gap: "5rem", padding: "2rem 5rem", minHeight: "24rem", flexShrink: 0,
    boxSizing: "border-box", border, borderRadius: "4rem", backgroundColor: "#203c4d" };
const copyScrollable = { ...column, maxHeight: "160rem", overflow: "auto" };
const buildingCopyScrollable = { ...column, gap: "3rem", maxHeight: "186rem", overflow: "auto",
    minHeight: 0, flexShrink: 0 };
const copyPreviewScrollable = { ...buildingCopyScrollable, maxHeight: "105rem" };
const copySideNames = { buy: "Buy", sell: "Sell", both: "Buy and sell" };

function copyBuildingLabel(actor) {
    const name = actor.name?.trim();
    const address = actor.address?.trim();
    const validAddress = address && !copyAssetKey.test(address) ? address : "";
    if (!name || copyAssetKey.test(name) || name === actor.id)
        return validAddress ? { name: validAddress, address: "" } : { name: "Unnamed building", address: "" };
    return { name, address: validAddress !== name ? validAddress : "" };
}

function copyIdentity(actor) {
    return h("div", { style: { ...column, gap: "2rem", minWidth: 0 } },
        h("strong", null, actor.name),
        actor.address && h("span", { style: dim }, actor.address));
}

function buildingCopyIdentity(actor) {
    const { name, address } = copyBuildingLabel(actor);
    return h("div", { style: { display: "flex", alignItems: "baseline", gap: "6rem", minWidth: 0, flex: 1 } },
        h("span", { style: copyIdentityName }, name),
        address && h("span", { style: copyIdentityAddress }, address));
}

function copyRowAction(label, action, actor, disabled) {
    const { name, address } = copyBuildingLabel(actor);
    return h("button", { type: "button", onClick: action, disabled, onMouseDown: stop,
        "aria-label": [label + " " + name, address].filter(Boolean).join(" · "),
        style: { padding: "2rem 5rem", minHeight: "19rem", fontSize: "11rem", color: "#edf5fb",
            backgroundColor: "#203c4d", border, borderRadius: "4rem", opacity: disabled ? .45 : 1 } }, label);
}

function copySearchResult(actor, action) {
    const { name, address } = copyBuildingLabel(actor);
    return h("button", { key: actor.id, type: "button", onClick: action, onMouseDown: stop,
        "aria-label": [name, address].filter(Boolean).join(" · "),
        style: { ...copyRow, flexShrink: 0, color: "#edf5fb", textAlign: "left", width: "100%" } },
        buildingCopyIdentity(actor));
}

function copyTradePreview(rule, side) {
    const mode = rule[side + "Mode"];
    const buyer = side === "buy";
    const districts = rule[side + "Districts"] ?? [];
    const deniedDistricts = rule[side + "DeniedDistricts"] ?? [];
    const partners = mode && mode !== 3 && mode !== 4 ? rule[side + "Partners"] ?? [] : [];
    const deniedPartners = rule[side + "DeniedPartners"] ?? [];
    const names = members => members.map(member => member.name +
        (member.priority > 1 ? " (P" + member.priority + ")" : "")).join(", ");
    const details = [
        mode && mode !== 2 && mode !== 4 && districts.length > 0 && "Districts · " + names(districts),
        mode === 5 && rule.preferredWaitMinutes > 0 && "Wait " + rule.preferredWaitMinutes + " in-game minutes",
        buyer && rule.buySource > 0 && sourceChoices.find(([id]) => id === rule.buySource)?.[1],
        !buyer && rule.sellConsumerMode === 2 && "Consumers only",
        deniedDistricts.length > 0 && "Excluded districts · " + names(deniedDistricts)
    ].filter(Boolean);
    const heading = buyer ? "Buy from" : "Sell to";
    const label = mode || details.length || deniedPartners.length ? modeLabel(mode, side) : "Game default";
    const partnerRow = (partner, excluded) => h("div", { key: (excluded ? "denied|" : "allowed|") + partner.id,
        style: { ...copyRow, ...(excluded ? {} : { borderColor: "#588c79", backgroundColor: "#244b43" }) } },
        excluded && h("span", { style: dim }, "Excluded"),
        buildingCopyIdentity(partner),
        partner.priority > 1 && h("span", { style: dim }, "P" + partner.priority));
    return h("div", { style: { ...column, gap: "3rem" }, role: "group", "aria-label": heading },
        h("div", null, h("span", { style: dim }, heading + " · "), h("strong", null, label)),
        details.map(detail => h("span", { key: detail, style: { ...dim, ...copyIdentityText } }, detail)),
        (partners.length > 0 || deniedPartners.length > 0) && h("div", { style: copyPreviewScrollable, onWheel: stop },
            partners.map(partner => partnerRow(partner, false)),
            deniedPartners.map(partner => partnerRow(partner, true))));
}

function BuildingCopyPanel({ state, frames }) {
    const [editing, setEditing] = React.useState("");
    const [query, setQuery] = React.useState("");
    const [submittedToken, setSubmittedToken] = React.useState("");
    const sourceId = state.source?.id;
    const direction = state.direction ?? "both";
    const targets = state.targets ?? (state.target ? [state.target] : []);
    const phase = editing || (state.source ? "target" : "source");
    const hasRule = Boolean(state.rule) && (direction !== "buy" || state.buyAvailable !== false) &&
        (direction !== "sell" || state.sellAvailable !== false);
    const ready = hasRule && !state.pick && !editing && state.preview?.token !== submittedToken;
    const review = ready ? state.preview : null;
    const options = policyList(state.resources).map(item => [item, recipeLabel(item)]);
    const directions = Object.entries(copySideNames).filter(([side]) => side === direction ||
        (side === "buy" ? state.buyAvailable !== false : side === "sell" ? state.sellAvailable !== false :
            state.buyAvailable !== false && state.sellAvailable !== false));

    const change = (command, value) => {
        setSubmittedToken(state.preview?.token ?? "");
        run(command, value);
    };

    React.useEffect(() => {
        setEditing("");
        setQuery("");
    }, [sourceId, state.goods, state.direction]);
    React.useEffect(() => {
        if (state.pick || query.trim().length < 2) return;
        const timer = setTimeout(() => run("buildingCopySearch", phase + "|" + query.trim()), 180);
        return () => clearTimeout(timer);
    }, [phase, query, state.pick]);

    function setPicker(next) {
        if (state.pick) run("buildingCopyMap", "");
        setEditing(next);
        setQuery("");
    }

    function receive(id) {
        change("buildingCopySelected", phase + "|" + id);
        setEditing("");
        setQuery("");
    }

    function startMap() {
        const mapPhase = phase.startsWith("replace:") ? "replace|" + phase.slice(8) : phase;
        setQuery("");
        change("buildingCopyMap", mapPhase);
    }

    function stopPicking(cancel) {
        if (state.pick) run(cancel ? "buildingCopyCancelPick" : "buildingCopyMap", cancel ? undefined : "");
        setEditing("");
        setQuery("");
    }

    const choosingSource = phase === "source";
    const replacing = phase.startsWith("replace:");
    const showPicker = choosingSource || hasRule;
    const matches = state.searchSide === phase && state.searchQuery === query.trim() ? state.matches : null;
    const copyCount = review?.targetCount ?? targets.length;
    const overrideCount = review?.districtTargets ?? (review?.district ? 1 : 0);
    const replacements = review?.conflicts ?? (review?.replaces ? 1 : 0);

    return h(PanelFrame, { frames, panelKey: "buildingCopy", title: "Copy to buildings",
        label: "Copy to buildings", style: { ...panelStyle, width: "440rem", right: "34rem", padding: "10rem", fontSize: "12rem" },
        close: () => run("buildingCopyClose"),
        footer: review && h("div", { style: copyTargetActions },
            button("Copy rule to " + copyCount + (copyCount === 1 ? " building" : " buildings"),
                () => change("buildingCopyApply", review.token), { active: true })) },
        h("div", { style: copyBox, role: "group", "aria-label": "Source building" },
            h("span", { style: dim }, "Source"),
            h("div", { style: oneLine },
                state.source ? buildingCopyIdentity(state.source) : h("span", { style: dim }, "Select a source building."),
                state.source && button("Change source", () => setPicker("source"), { disabled: Boolean(state.pick) }))),
        state.source && h("div", { style: list },
            h(Choice, { label: "Goods", value: state.goods,
                update: resource => change("buildingCopyGoods", resource), entries: options }),
            h(Choice, { label: "Copy", value: direction,
                update: side => change("buildingCopyDirection", side), entries: directions })),
        state.source && !hasRule && !state.message && h("span", { style: dim }, "No saved trade rule for this resource."),
        showPicker && h("div", { style: copyBox, role: "group", "aria-label": "Choose building" },
            h("strong", null, choosingSource ? "Choose a source" : replacing ? "Choose a replacement" :
                "Buildings · " + targets.length + " selected"),
            state.pick ? h(React.Fragment, null,
                h("span", { role: "status", style: dim }, choosingSource || replacing ?
                    "Select a building on the map." : "Select buildings on the map, then choose Done."),
                h("div", { style: copyTargetActions },
                    button("Use selected", () => run("buildingCopySelected", phase + "|selection")),
                    button("Cancel selection", () => stopPicking(true)),
                    button("Done", () => stopPicking(false), { active: true }))) :
                h("div", { style: oneLine },
                    h("input", { type: "search", maxLength: 100, value: query,
                        "aria-label": "Search by name or address", placeholder: "Search by name or address",
                        onChange: event => setQuery(event.target.value), onMouseDown: stop, onKeyDown: stop,
                        style: { ...copyInputStyle, minWidth: 0, flex: 1 } }),
                    button(choosingSource || replacing ? "Pick on map" : "Add on map", startMap),
                    editing && button("Cancel selection", () => stopPicking(true))),
            !state.pick && query.trim().length >= 2 && matches && h("div", { style: buildingCopyScrollable, onWheel: stop,
                role: "group", "aria-label": "Matching buildings" },
                matches.length ? matches.map(match => copySearchResult(match, () => receive(match.id))) :
                    h("span", { style: dim }, "No matching buildings."))),
        targets.length > 0 && h("div", { style: buildingCopyScrollable, onWheel: stop, role: "group", "aria-label": "Target buildings" },
            targets.map(target => h("div", { key: target.id, style: copyRow },
                h("span", { "aria-hidden": true, style: { flexShrink: 0, color: "#97e1bb" } }, "✓"),
                buildingCopyIdentity(target),
                h("div", { style: copyTargetActions },
                    copyRowAction("Change", () => setPicker("replace:" + target.id), target, Boolean(state.pick)),
                    copyRowAction("Remove", () => change("buildingCopyRemove", target.id), target, Boolean(state.pick)))))),
        hasRule && h("div", { style: copyTargetPreviewBox, role: "group", "aria-label": "What will be copied" },
            h("strong", null, "What will be copied"),
            h("span", { style: dim }, [recipeLabel(state.goods), copySideNames[direction]].join(" · ")),
            direction !== "sell" && copyTradePreview(state.rule, "buy"),
            direction !== "buy" && copyTradePreview(state.rule, "sell"),
            replacements > 0 && h("span", { style: dim }, "Replaces " + replacements + " existing building " +
                (replacements === 1 ? "rule." : "rules.")),
            replacements > 0 && h("div", { style: copyPreviewScrollable, onWheel: stop },
                (review.conflictTargets ?? []).map(item => h("div", { key: item.id, style: copyRow }, buildingCopyIdentity(item)))),
            overrideCount > 0 && h("span", { style: dim }, "District policy takes priority for " + overrideCount +
                (overrideCount === 1 ? " target." : " targets."))),
        state.message && h("span", { role: "status", style: dim }, state.message));
}

function PolicyReview({ preview, canApplyOptions = false }) {
    const [includeOptions, setIncludeOptions] = React.useState(false);
    const missingBuildings = policyList(preview.missingBuildings);
    const missingDistricts = policyList(preview.missingDistricts);
    const conflictExamples = policyList(preview.conflictExamples);
    const fileIssues = policyList(preview.fileIssues);
    const options = canApplyOptions && includeOptions ? "+options" : "";
    const apply = mode => run("policyApply", mode + options + "|" + preview.token);
    return h("div", { style: box, role: "group", "aria-label": "Policy review" },
        h("strong", null, preview.name),
        Number.isInteger(preview.targetBuildings) && h("span", null,
            `${preview.targetBuildings} buildings · ${preview.targetRules} matching resource rules`),
        h("span", null, `${preview.newRules} new · ${preview.sameRules} unchanged · ${preview.conflicts} conflicts · ${preview.unmatchedRules} skipped`),
        missingBuildings.length > 0 && h("span", { style: dim },
            "Unmatched buildings (" + missingBuildings.length + ") · " + missingBuildings.slice(0, 12).join(", ")),
        missingDistricts.length > 0 && h("span", { style: dim },
            "Unmatched districts · " + missingDistricts.slice(0, 12).join(", ")),
        conflictExamples.length > 0 && h("span", { style: dim },
            "Conflicts · " + conflictExamples.join(", ")),
        fileIssues.length > 0 && h("span", { style: dim }, fileIssues.join(" · ")),
        canApplyOptions && button("Apply saved mod options",
            policyClick(() => setIncludeOptions(!includeOptions)), { active: includeOptions, pressed: includeOptions }),
        h("div", { style: list },
            button(preview.conflicts ? "Apply and keep current rules" : "Apply", () => apply("keep"),
                { disabled: !preview.token || (!preview.newRules && !options) }),
            preview.conflicts > 0 && button("Apply and overwrite conflicts", () => apply("overwrite"),
                { disabled: !preview.token })));
}

function PolicyTools({ state, frames, close }) {
    const [file, setFile] = React.useState("");
    const [requestedFile, setRequestedFile] = React.useState("");
    const files = policyList(state.files);
    const filename = files.includes(file) ? file : (files[0] ?? "");
    const preview = state.preview?.kind === "file" && state.preview.name === filename && filename === requestedFile
        ? state.preview : null;
    const canApplyOptions = !state.replay && Boolean(preview?.options || preview?.producerOrders || preview?.hasBaseStock);
    return h(PanelFrame, { frames, panelKey: "policy", title: policyToolsLabel, label: policyToolsLabel,
        style: panelStyle, close },
        state.message && h("span", { role: "status", style: dim }, state.message),
        h("div", { style: box },
            h("strong", null, "Export rules"),
            h("div", { style: list },
                button("City", () => run("policyExport", "city")),
                button("Selected district", () => run("policyExport", "district")),
                button("Selected building", () => run("policyExport", "building"))),
            h("span", { style: { ...dim, overflowWrap: "break-word" } }, state.folder)),
        h("div", { style: box },
            h("strong", null, "Import rules"),
            h(Choice, { label: "Policy file", value: filename, update: setFile, entries: files.map(name => [name, name]) }),
            h("div", { style: oneLine },
                button("Refresh files", policyClick(() => { setRequestedFile(""); run("policyBrowse"); })),
                button("Preview import", () => {
                    setRequestedFile(filename);
                    run("policyPreview", filename);
                }, { disabled: !filename }))),
        preview && h(PolicyReview, { key: preview.token, preview, canApplyOptions }));
}

const districtPanelStyle = { ...panelStyle, right: "24rem", width: "390rem", minWidth: "275rem",
    maxWidth: "90vw", maxHeight: "76vh", zIndex: panelStyle.zIndex + 2, padding: "10rem", gap: "6rem",
    color: "#f0f0f0", backgroundColor: "#191919", borderColor: "#777" };
const districtScroll = { ...column, gap: "2rem", padding: "3rem", maxHeight: "134rem", overflow: "auto" };
const districtPartnerRowHeight = 16;
const districtPartnerList = { maxHeight: `${districtPartnerRowHeight * 5}rem`, overflow: "auto", flexShrink: 0 };
const districtPartnerRow = { height: `${districtPartnerRowHeight}rem`, lineHeight: `${districtPartnerRowHeight}rem`,
    fontSize: "11rem", padding: "0 4rem", whiteSpace: "nowrap", overflow: "hidden", textOverflow: "ellipsis" };
const districtModes = (role, side) => [
    ["unchanged", "Leave unchanged"],
    ["inherit", "Building rule"],
    ["any", side === "buy" ? "Any supplier" : "Any buyer"],
    ...((side === "sell" || role === "Cargo") ? [["block", side === "buy" ? "No buying" : "No selling"]] : [])
];

function districtSideText(side, direction) {
    if (!side) return "Leave unchanged";
    if (side.mode === "selected") return side.partners.length + " selected";
    return districtModes("Cargo", direction).find(([key]) => key === side.mode)?.[1] ?? side.mode;
}

function DistrictPartnerNames({ partners, label }) {
    return h("div", { role: "list", "aria-label": label, style: districtPartnerList, onWheel: stop },
        partners.map(partner => h("div", { key: partner.id, role: "listitem", title: partner.name,
            style: districtPartnerRow }, partner.name)));
}

function DistrictRuleSide({ side, direction }) {
    if (!side) return null;
    const buy = direction === "buy";
    return h("div", null,
        h("div", null, (buy ? "Buy" : "Sell") + " · " + districtSideText(side, direction)),
        side.mode === "selected" && h(DistrictPartnerNames, { partners: side.partners,
            label: buy ? "Rule suppliers" : "Rule buyers" }));
}

function DistrictButton({ label, children, action, active, disabled, role, checked }) {
    return h("button", {
        type: "button", role, "aria-label": label, "aria-checked": checked, onMouseDown: stop,
        onClick: policyClick(action), disabled,
        style: { backgroundColor: active ? "#535353" : "#292929", color: "#f0f0f0", border: "1rem solid #777",
            padding: "3rem 6rem", borderRadius: "3rem", minWidth: 0, textAlign: "left", fontSize: "13rem",
            overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", opacity: disabled ? .5 : 1 }
    }, children ?? label);
}

function DistrictCheck({ label, checked, onClick }) {
    return h(DistrictButton, { label, checked, role: "checkbox", action: onClick, active: checked },
        (checked ? "☑  " : "☐  ") + label);
}

function DistrictChooser({ label, value, entries, disabled, update, popup, setPopup }) {
    const opened = popup === label;
    return h("div", { style: { ...column, gap: "3rem", flex: "1 1 0rem", minWidth: 0 } },
        h("span", { style: { fontSize: "12rem" } }, label),
        h(DistrictButton, { label, active: opened, disabled: disabled || !entries.length, action: () => setPopup(opened ? "" : label) },
            (entries.find(([id]) => id === value)?.[1] ?? "Select") + " ▾"),
        opened && !disabled && h("div", { style: districtScroll, onWheel: stop },
            entries.map(([id, name]) => h(DistrictButton, { key: id, label: name, active: id === value, action: () => {
                update(id);
                setPopup("");
            } }))));
}

function DistrictPicker({ label, popup, setPopup, value, children, extra, summary }) {
    const opened = popup === label;
    return h("div", { style: { ...column, gap: "3rem", minWidth: 0 } },
        h("div", { style: { ...oneLine, gap: "5rem", justifyContent: "flex-start" } },
            h("span", { style: { width: "62rem", flexShrink: 0, fontSize: "12rem" } }, label),
            h("div", { style: { display: "flex", flex: "1", minWidth: 0 } },
                h(DistrictButton, { label, active: opened, action: () => setPopup(opened ? "" : label) }, value + " ▾")),
            extra),
        opened ? h("div", { style: districtScroll, onWheel: stop }, children) : summary);
}

function DistrictPolicyEditor({ state, role, setRole }) {
    const [rows, setRows] = React.useState(() => state.rows ?? []);
    const [targets, setTargets] = React.useState([]);
    const [sides, setSides] = React.useState({ buy: null, sell: null });
    const [popup, setPopup] = React.useState("");
    const [query, setQuery] = React.useState("");
    const [status, setStatus] = React.useState("");
    const [dirty, setDirty] = React.useState(false);
    const [reviewing, setReviewing] = React.useState(false);
    const mapNumber = React.useRef(state.map?.number);
    const availableGoods = policyList(state.goods).sort((a, b) => compareLabels(recipeLabel(a), recipeLabel(b)));
    const visibleGoods = popup === "Goods" && query.trim()
        ? availableGoods.filter(good => recipeLabel(good).toLowerCase().includes(query.trim().toLowerCase()))
        : availableGoods;
    const directions = { buy: "Buy from", sell: "Sell to" };
    const searchDirection = popup === directions.buy ? "buy" : popup === directions.sell ? "sell" : "";

    React.useEffect(() => {
        const partner = state.map?.partner;
        const direction = state.map?.side;
        if (!partner || !direction || mapNumber.current === state.map.number) return;
        mapNumber.current = state.map.number;
        choosePartner(direction, partner, true);
    }, [state.map?.number, state.map?.side]);
    React.useEffect(() => {
        if (!searchDirection || query.trim().length < 2) return;
        const timer = setTimeout(() => run("districtSearch", JSON.stringify({ side: searchDirection, query })), 180);
        return () => clearTimeout(timer);
    }, [searchDirection, query]);

    function choosePartner(direction, partner, add) {
        setSides(old => {
            const current = old[direction]?.mode === "selected" ? old[direction].partners : [];
            const found = current.some(item => item.id === partner.id);
            if (found === add) return old;
            const partners = add ? [...current, partner] : current.filter(item => item.id !== partner.id);
            return { ...old, [direction]: partners.length ? { mode: "selected", partners } : null };
        });
    }

    function resetInputs() {
        setTargets([]);
        setSides({ buy: null, sell: null });
        setPopup("");
        setQuery("");
        setStatus("");
        if (state.map?.side) run("districtMap", "");
    }

    function stage() {
        const next = new Map(rows.map(row => [row.role + "|" + row.goods, row]));
        for (const resource of targets) {
            const key = role + "|" + resource;
            const before = next.get(key);
            next.set(key, { role, goods: resource,
                buy: sides.buy ?? before?.buy ?? null, sell: sides.sell ?? before?.sell ?? null });
        }
        setRows([...next.values()]);
        setDirty(true);
        setStatus(targets.includes("*") ? "Default staged" : targets.length + (targets.length === 1 ? " good staged" : " goods staged"));
        setPopup("");
    }

    function openPicker(label) {
        setPopup(label);
        setQuery("");
    }

    function sidePicker(direction) {
        const label = directions[direction];
        const side = sides[direction];
        const picking = state.map?.side === direction;
        const title = direction === "buy" ? "suppliers" : "buyers";
        const marked = side?.partners ?? [];
        const matches = state.search?.query === query && state.search?.side === direction && query.trim().length >= 2
            ? state.search.results : [];
        const displayed = [...new Map([...marked, ...matches].map(item => [item.id, item])).values()];
        return h(DistrictPicker, { label, popup, setPopup: openPicker, value: districtSideText(side, direction),
            summary: side?.mode === "selected" && h(DistrictPartnerNames, { partners: marked, label: "Selected " + title }),
            extra: h(DistrictButton, { label: "Pick " + direction + " " + title + " on map", active: picking, action: () => {
                setPopup("");
                run("districtMap", picking ? "" : direction);
            } }, "Map") },
            h("input", { type: "text", maxLength: 100, "aria-label": "Search " + title, placeholder: "Search by name",
                value: popup === label ? query : "", onMouseDown: stop, onKeyDown: stop,
                onChange: event => setQuery(event.target.value),
                style: { ...inputStyle, width: "auto", backgroundColor: "#242424", borderColor: "#777", color: "#eee" } }),
            districtModes(role, direction).map(([mode, name]) => h(DistrictCheck, { key: mode, label: name,
                checked: (side?.mode ?? "unchanged") === mode,
                onClick: () => setSides({ ...sides, [direction]: mode === "unchanged" ? null : { mode, partners: [] } }) })),
            displayed.map(partner => {
                const checked = marked.some(item => item.id === partner.id);
                return h(DistrictCheck, { key: partner.id, label: partner.name, checked,
                    onClick: () => choosePartner(direction, partner, !checked) });
            }),
            query.trim().length >= 2 && state.search?.side === direction && state.search?.query === query && !matches.length &&
                h("span", { style: { fontSize: "12rem" } }, "No matches"));
    }

    const rowGroups = new Map();
    for (const row of rows.filter(row => row.role === role)) {
        const key = JSON.stringify([row.goods === "*", row.buy, row.sell]);
        if (!rowGroups.has(key)) rowGroups.set(key, { buy: row.buy, sell: row.sell, goods: [] });
        rowGroups.get(key).goods.push(row.goods);
    }
    const allGoods = targets.includes("*");
    const goodsLabel = allGoods ? "All goods (default)" : targets.length === 0 ? "Select goods"
        : targets.length === 1 ? recipeLabel(targets[0]) : targets.length + " goods";

    if (reviewing && state.district) {
        const key = row => row.role + "|" + row.goods;
        const comparableSides = row => row ? JSON.stringify([row.buy, row.sell]) : null;
        const before = new Map((state.rows ?? []).map(row => [key(row), row]));
        const after = new Map(rows.map(row => [key(row), row]));
        const changed = [...new Set([...before.keys(), ...after.keys()])]
            .filter(id => comparableSides(before.get(id)) !== comparableSides(after.get(id)));
        const districtName = state.districts.find(item => item.id === state.district)?.name ?? state.district;
        return h("div", { style: column, role: "group", "aria-label": "Review district policy changes" },
            h("strong", null, districtName),
            changed.length === 0 && h("span", null, "No rules have changed."),
            h("div", { style: districtScroll, onWheel: stop }, changed.map(id => {
                const previous = before.get(id);
                const next = after.get(id);
                const { role, goods } = next ?? previous;
                return h("div", { key: id, style: { ...box, gap: "3rem", fontSize: "12rem" } },
                    h("strong", null, `${roles[role] ?? role} · ${goods === "*" ? "All goods (default)" : recipeLabel(goods)}`),
                    h("span", { style: dim }, !next ? "Rule will be removed" : previous ? "Rule will be updated" : "Rule will be added"),
                    next && h(DistrictRuleSide, { side: next.buy, direction: "buy" }),
                    next && h(DistrictRuleSide, { side: next.sell, direction: "sell" }));
            })),
            h("div", { style: list },
                h(DistrictButton, { label: "Back to editing", action: () => setReviewing(false) }),
                h(DistrictButton, { label: "Save district policy", active: true,
                    disabled: changed.length === 0 || Boolean(state.map?.side),
                    action: () => {
                        setReviewing(false);
                        run("districtSave", JSON.stringify({ district: state.district, session: state.session,
                            revision: state.revision, rows }));
                    } })));
    }

    return h(React.Fragment, null,
        h("div", { style: { ...oneLine, alignItems: "flex-start" } },
            h(DistrictChooser, { label: "District", value: state.district,
                entries: state.districts.map(item => [item.id, item.name]), disabled: dirty, popup, setPopup: openPicker,
                update: id => run("districtSelect", id) }),
            h(DistrictChooser, { label: "Business type", value: role,
                entries: Object.entries({ ...roles, Commercial: "Commercial" }), popup, setPopup: openPicker, update: next => {
                    setRole(next);
                    resetInputs();
                } })),
        state.district && h(React.Fragment, null,
            h(DistrictPicker, { label: "Goods", popup, setPopup: openPicker, value: goodsLabel },
                h("input", { type: "text", maxLength: 100, "aria-label": "Search goods", placeholder: "Search goods",
                    value: popup === "Goods" ? query : "", onMouseDown: stop, onKeyDown: stop,
                    onChange: event => setQuery(event.target.value),
                    style: { ...inputStyle, width: "auto", backgroundColor: "#242424", borderColor: "#777", color: "#eee" } }),
                h(DistrictCheck, { label: "All goods (default)", checked: allGoods,
                    onClick: () => setTargets(allGoods ? [] : ["*"]) }),
                visibleGoods.map(good => h(DistrictCheck, { key: good, label: recipeLabel(good),
                    checked: allGoods || targets.includes(good), onClick: () => {
                        const next = new Set(allGoods ? availableGoods : targets);
                        if (next.has(good)) next.delete(good);
                        else next.add(good);
                        setTargets([...next]);
                    } }))),
            sidePicker("buy"), sidePicker("sell"),
            state.map?.side && h("div", { style: oneLine },
                h("span", { role: "status" }, directions[state.map.side] + " · " +
                    (sides[state.map.side]?.partners?.length ?? 0) + " selected"),
                h("div", { style: list },
                    h(DistrictButton, { label: "Use selected", action: () => run("districtUseSelected") }),
                    h(DistrictButton, { label: "Done", action: () => run("districtMap", "") }))),
            h("div", { style: oneLine },
                h(DistrictButton, { label: "Clear", action: resetInputs }),
                h(DistrictButton, { label: "Apply to goods", action: stage,
                    disabled: !!state.map?.side || !targets.length || (!sides.buy && !sides.sell) })),
            h("div", { style: { ...oneLine, alignItems: "baseline" } },
                h("strong", null, "Rules"), status && h("span", { role: "status", style: { fontSize: "12rem" } }, status)),
            h("div", { style: districtScroll, onWheel: stop },
                [...rowGroups.values()].map(row => {
                    const title = row.goods.includes("*") ? "All goods (default)" : row.goods.map(recipeLabel).join(", ");
                    return h("div", { key: row.goods.join("|"),
                        style: { ...oneLine, alignItems: "flex-start", padding: "3rem", fontSize: "12rem" } },
                        h("div", { style: { flex: 1, minWidth: 0, overflowWrap: "break-word" } },
                            h("strong", null, title),
                            h(DistrictRuleSide, { side: row.buy, direction: "buy" }),
                            h(DistrictRuleSide, { side: row.sell, direction: "sell" })),
                        h("div", { style: { ...list, flexShrink: 0 } },
                            h(DistrictButton, { label: "Edit rule for " + title, action: () => {
                                resetInputs();
                                setTargets(row.goods);
                                setSides({ buy: row.buy, sell: row.sell });
                            } }, "Edit"),
                            h(DistrictButton, { label: "Remove rule for " + title, action: () => {
                                setRows(rows.filter(item => item.role !== role || !row.goods.includes(item.goods)));
                                setStatus("Removal staged");
                                setDirty(true);
                            } }, "×")));
                })),
            h("div", { style: oneLine },
                dirty && h(DistrictButton, { label: "Discard changes", action: () => {
                    setRows(state.rows ?? []);
                    setDirty(false);
                    resetInputs();
                } }),
                h(DistrictButton, { label: reviewSaveLabel, active: dirty, disabled: !dirty || !!state.map?.side,
                    action: () => setReviewing(true) }))),
        state.note && h("span", { role: "status", style: { fontSize: "12rem" } }, state.note));
}

function DistrictCopyPanel({ state }) {
    const copy = state.copy;
    const [targetIds, setTargetIds] = React.useState([]);
    const [open, setOpen] = React.useState(false);
    const [role, setRole] = React.useState(copy.role || "Commercial");
    const [allGoods, setAllGoods] = React.useState(false);
    const [changeSource, setChangeSource] = React.useState(!copy.source);
    const [query, setQuery] = React.useState("");
    const [submittedToken, setSubmittedToken] = React.useState("");
    const sourceId = copy.source?.id;
    const targets = (state.districts ?? []).filter(item => targetIds.includes(item.id));
    const goods = allGoods ? "*" : copy.goods;
    const direction = copy.direction === "sell" ? "sell" : "buy";
    const goodLabel = allGoods ? "All goods (default)" : copy.goods ? recipeLabel(copy.goods) : "Select a resource";
    const districtsInReview = copy.preview?.districts ?? [];
    const reviewing = !changeSource && !copy.pick && copy.preview?.token !== submittedToken &&
        copy.preview?.role === role && copy.preview?.goods === goods &&
        districtsInReview.length === targets.length && districtsInReview.every(item => targetIds.includes(item.id));
    const hasReplacements = reviewing && districtsInReview.some(item => item.replaces);
    const exceptions = reviewing ? districtsInReview.reduce((count, item) => count + (item.specificRules ?? 0), 0) : 0;
    const changes = reviewing ? districtsInReview.filter(item => item.changes).length : 0;

    React.useEffect(() => {
        setChangeSource(!sourceId);
        setQuery("");
        if (copy.role) setRole(copy.role);
    }, [sourceId]);
    React.useEffect(() => {
        if (!changeSource || copy.pick || query.trim().length < 2) return;
        const timer = setTimeout(() => run("districtCopySearch", query.trim()), 180);
        return () => clearTimeout(timer);
    }, [changeSource, query, copy.pick]);

    function setTarget(id, checked) {
        setTargetIds(current => checked ? [...current, id] : current.filter(item => item !== id));
    }

    function cancelSource() {
        if (copy.pick) run("districtCopyMap", "cancel");
        setChangeSource(false);
        setQuery("");
    }

    function selectSource(id) {
        setSubmittedToken(copy.preview?.token ?? "");
        run("districtCopySource", id);
        setChangeSource(false);
        setQuery("");
    }

    function readableRule(rule) {
        if (rule?.mode === "selected")
            return (direction === "buy" ? "Only from " : "Only to ") + (rule.partners ?? [])
                .map(item => item.name + (item.priority > 1 ? " (P" + item.priority + ")" : "")).join(", ");
        return districtSideText(rule, direction);
    }

    const matches = copy.search?.query === query.trim() ? copy.search.results : null;
    return h(React.Fragment, null,
        h("div", { style: box, role: "group", "aria-label": "Source building" },
            h("span", { style: dim }, "Source"),
            h("div", { style: oneLine },
                copy.source ? copyIdentity(copy.source) : h("span", { style: dim }, "Select a source building."),
                copy.source && button("Change source", () => { setChangeSource(true); setQuery(""); },
                    { disabled: Boolean(copy.pick) })),
            copy.source && h(Choice, { label: copySideNames[direction], value: copy.goods,
                update: value => {
                    setSubmittedToken(copy.preview?.token ?? "");
                    run("districtCopyGoods", value);
                },
                entries: policyList(copy.resources).map(item => [item, recipeLabel(item)]) }),
            copy.error && h("span", { role: "status", style: dim }, copy.error),
            changeSource && h(React.Fragment, null,
                copy.pick ? h(React.Fragment, null,
                    h("span", { role: "status" }, "Select a building on the map."),
                    copy.candidate && copyIdentity(copy.candidate),
                    h("div", { style: copyActionRow },
                        button("Cancel selection", cancelSource),
                        button("Use selected", () => selectSource("selection"), { active: true, disabled: !copy.candidate }))) :
                    h("div", { style: oneLine },
                        h("input", { type: "search", maxLength: 100, value: query,
                            "aria-label": "Search by name or address", placeholder: "Search by name or address",
                            onChange: event => setQuery(event.target.value), onMouseDown: stop, onKeyDown: stop,
                            style: { ...copyInputStyle, minWidth: 0, flex: 1 } }),
                        button("Pick on map", () => { setQuery(""); run("districtCopyMap", "pick"); }),
                        copy.source && button("Cancel selection", cancelSource)),
                !copy.pick && query.trim().length >= 2 && matches && h("div", { style: copyScrollable, onWheel: stop },
                    matches.length ? matches.map(match => button([match.name, match.address].filter(Boolean).join(" · "),
                        () => selectSource(match.id), { key: match.id })) : h("span", { style: dim }, "No matching buildings.")))),
        h("div", { style: box, role: "group", "aria-label": "Target districts" },
            h("span", { style: dim }, "Districts · " + targets.length + " selected"),
            button("Select districts", () => setOpen(!open), { active: open, pressed: open }),
            open && h("div", { style: copyScrollable, onWheel: stop },
                (state.districts ?? []).map(item => {
                    const checked = targetIds.includes(item.id);
                    return h(DistrictCheck, { key: item.id, label: item.name, checked,
                        onClick: () => setTarget(item.id, !checked) });
                })),
            targets.length > 0 && h("div", { style: list }, targets.map(item =>
                button(item.name + " ×", () => setTarget(item.id, false), { key: item.id }))),
            h(Choice, { label: "Building type", value: role, update: setRole, entries: Object.entries(roles) }),
            copy.goods && h("div", { style: list, role: "group", "aria-label": "Apply rule to" },
                button("All goods (default)", () => setAllGoods(true), { active: allGoods, pressed: allGoods }),
                button(recipeLabel(copy.goods) + " only", () => setAllGoods(false), { active: !allGoods, pressed: !allGoods }))),
        copy.rule && h("div", { style: copyResultBox, role: "group", "aria-label": "What will be copied" },
            h("strong", null, "What will be copied"),
            h("span", null, [roles[role], goodLabel, targets.length ? targets.length +
                (targets.length === 1 ? " district" : " districts") : null].filter(Boolean).join(" · ")),
            h("span", null, copySideNames[direction] + " · " + readableRule(copy.rule)),
            h("span", { style: dim }, "Applies to current and future buildings."),
            allGoods && h("span", { style: dim }, exceptions > 0 ? exceptions +
                " specific goods rules take priority." : "Specific goods rules take priority."),
            hasReplacements && h("div", { style: column },
                h("strong", null, "Existing district rules to replace"),
                districtsInReview.filter(item => item.replaces).map(item => h("span", { key: item.id },
                    item.name + (item.previous ? " · " + readableRule(item.previous) : ""))))),
        h("div", { style: copyActionRow },
            reviewing && changes === 0 && h("span", { style: dim }, "The selected districts already have this rule."),
            reviewing && changes > 0 ? button("Apply to " + districtsInReview.length +
                (districtsInReview.length === 1 ? " district" : " districts"),
                () => {
                    setSubmittedToken(copy.preview.token);
                    run("districtCopyApply", copy.preview.token);
                }, { active: true }) :
                !reviewing && button(reviewSaveLabel, () => run("districtCopyPreview", JSON.stringify({
                    districts: targets.map(item => item.id), role, goods
                })), { disabled: !copy.rule || !targets.length || !goods || changeSource || copy.pick })),
        state.note && h("span", { role: "status", style: dim }, state.note));
}

function DistrictPolicyPanel({ state, frames }) {
    const [role, setRole] = React.useState("Commercial");
    return h(PanelFrame, { frames, panelKey: "district", title: "District policy", label: "District policy",
        style: state.copy ? { ...panelStyle, width: "440rem", right: "34rem" } : districtPanelStyle,
        closeStyle: state.copy ? undefined : { backgroundColor: "#292929", borderColor: "#777" },
        close: () => run("districtClose") },
        state.copy ? h(DistrictCopyPanel, { key: state.session, state }) :
            h(DistrictPolicyEditor, { key: [state.session, state.district, state.saved].join("|"), state, role, setRole }));
}

function MainPanel({ state, frames, showFiles, showQueues }) {
    const reset = state.resetCity;
    return h(PanelFrame, { frames, panelKey: "main", title: "MSA SUPPLY CHAIN CONTROL", label: "MSA SUPPLY CHAIN CONTROL",
        style: { ...panelStyle, zIndex: panelStyle.zIndex + 1 }, close: () => run("policyClose") },
        state.message && h("span", { role: "status", style: dim }, state.message),
        button("Open selected building", () => { run("policyClose"); run("useSelection"); },
            { disabled: !state.selectedId }),
        button(state.steeringPaused ? "Resume supply control" : "Pause supply control",
            () => run("policySteering", state.steeringPaused ? "resume" : "pause"),
            { disabled: !state.steeringAvailable }),
        state.steeringPaused && h("span", { style: dim }, "The game handles new trades while supply control is paused."),
        button("District policy", () => run("districtOpen")),
        button("Building copy", () => run("buildingCopyOpen", "main"), { disabled: !state.steeringAvailable }),
        state.policyToolsEnabled && button(policyToolsLabel, policyClick(showFiles)),
        button("Manage Queues", policyClick(showQueues)),
        reset?.token ? h("div", { style: box, role: "group", "aria-label": "Reset city rules" },
            h("strong", null, "Reset city rules for " + reset.city + "?"),
            h("span", null, `${reset.rules} rules. A backup will be saved before the reset.`),
            h("div", { style: list },
                button("Cancel", () => run("policyResetCancel")),
                button("Reset city rules", () => run("policyResetApply", reset.token)))) :
            button("Reset city rules…", () => run("policyResetPreview")));
}

const cityBookingColumns = [
    ["checked", "", "0 0 16rem"], ["resource", "Goods", "0.8 1 0"], ["from", "From", "1.2 1 0"],
    ["to", "To", "1.2 1 0"], ["mode", "Transport", "0.65 1 0"],
    ["outgoingKg", "Out (t)", "0.63 1 0"], ["incomingKg", "In (t)", "0.63 1 0"],
    ["loadedKg", "Loaded (t)", "0.75 1 0"], ["status", "Status", "1.35 1 0"]
];
const cityBookingWeightLabels = { outgoingKg: "Booked out", incomingKg: "Booked in", loadedKg: "Loaded" };
const cityBookingTableRow = { ...bookingLine, boxSizing: "border-box", height: "18rem", flexShrink: 0,
    fontSize: "10rem", lineHeight: "14rem", gap: "4rem", padding: "1rem 2rem", borderBottom: border };
const cityBookingCell = { minWidth: 0, display: "flex", alignItems: "center", gap: "2rem" };
const cityBookingActionStyle = { padding: "0 2rem", flexShrink: 0, fontSize: "10rem", lineHeight: "11rem", cursor: "pointer" };
const cityBookingPageSize = 40;

function cityBookingCellText(text, control) {
    const title = control?.title ?? text;
    const onClick = control ? policyClick(control.action) : undefined;
    // Keep the text in the cell's normal flow. Gameface dropped the labels of the previous full-width buttons.
    return h(React.Fragment, null,
        h("span", { title, onClick, onMouseDown: control ? stop : undefined,
            style: { ...bookingTerminal, ...(control ? { cursor: "pointer", color: "#acd5ec" } : {}) } }, text),
        control && button(control.icon, onClick, { title, ariaLabel: control.ariaLabel, expanded: control.expanded,
            active: control.active, compact: true, style: cityBookingActionStyle }));
}

function CityBookingHeader({ sort }) {
    return h("div", { role: "row", style: { ...cityBookingTableRow, fontWeight: "bold" } },
        cityBookingColumns.map(([key, title, flex]) => {
            const direction = key === sort.column ? (sort.descending ? "descending" : "ascending") : undefined;
            return h("div", { key, role: "columnheader", "aria-label": key === "checked" ? "Selection" : undefined,
                "aria-sort": direction, style: { ...cityBookingCell, flex } }, cityBookingCellText(title));
        }));
}

function CityBookingSort({ sort, changeSort, disabled }) {
    return h("div", { role: "group", "aria-label": "Sort by weight", style: { ...list, alignItems: "center" } },
        h("span", { style: dim }, "Sort by weight"),
        ...Object.entries(cityBookingWeightLabels).map(([field, label]) => {
            const active = sort.column === field;
            const arrow = active ? (sort.descending ? " ↓" : " ↑") : "";
            return button(`${label} (t)${arrow}`, () => changeSort(field), {
                key: field, ariaLabel: `Sort by ${label.toLowerCase()}`, active, pressed: active, disabled, compact: true,
                title: active && !sort.descending ? "Largest first" : "Smallest first",
                style: { whiteSpace: "nowrap", flexShrink: 0 }
            });
        }));
}

const cityBookingStatus = row => [row.transportStatus, row.status || (row.canRemove ? "Can remove" : "Protected")]
    .filter(Boolean).join(" · ");
const cityBookingTonnes = value => Number.isFinite(value) ? tons(value) : emptyCell;

function compareCityBookingWeights(left, right, { column, descending }) {
    const a = left[column];
    const b = right[column];
    if (!Number.isFinite(a)) return Number.isFinite(b) ? 1 : 0;
    if (!Number.isFinite(b)) return -1;
    return descending ? b - a : a - b;
}

function CityBookingRow({ row, checked, toggle, locked, showStatus, statusOpen }) {
    const focus = (id, name, side) => cityBookingCellText(name || emptyCell, id && { icon: "Go",
        action: () => trigger(stockGroup, "cityBookingsFocus", id), ariaLabel: `${side}: ${name}` });
    const weight = field => {
        const value = cityBookingTonnes(row[field]);
        return h("span", { style: bookingTerminal, title: `${cityBookingWeightLabels[field]}: ${value}` +
            (Number.isFinite(row[field]) ? " t" : "") }, value);
    };
    const values = {
        checked: h("button", { type: "button", role: "checkbox", "aria-checked": checked,
            "aria-label": `Select booking: ${recipeLabel(row.resource)}, ${row.from} to ${row.to}`,
            onClick: policyClick(toggle), onMouseDown: stop, disabled: locked || !row.canRemove,
            style: { display: "block", width: "13rem", height: "13rem", padding: 0, borderRadius: "2rem",
                fontSize: "10rem", lineHeight: "11rem", cursor: "pointer", color: "#f0fff2", border,
                opacity: locked || !row.canRemove ? 0.4 : 1,
                backgroundColor: checked ? "#197342" : "#203c4d" } }, checked ? "✓" : ""),
        resource: cityBookingCellText(recipeLabel(row.resource)),
        from: focus(row.fromId, row.from, "From"),
        to: focus(row.toId, row.to, "To"),
        mode: cityBookingCellText(row.mode === "Car" ? "Truck" : row.mode || emptyCell),
        outgoingKg: weight("outgoingKg"), incomingKg: weight("incomingKg"), loadedKg: weight("loadedKg"),
        status: cityBookingCellText(cityBookingStatus(row), { icon: "Details", action: showStatus,
            ariaLabel: `Booking status: ${recipeLabel(row.resource)}, ${row.from} to ${row.to}`,
            expanded: statusOpen, active: statusOpen })
    };
    return h("div", { role: "row", style: cityBookingTableRow }, cityBookingColumns.map(([key, , flex]) =>
        h("div", { key, role: "cell", style: { ...cityBookingCell, flex } }, values[key])));
}

function CityBookingStatus({ row, close }) {
    const bookingTime = [row.bookedGameDate, row.bookedGameTime].filter(Boolean).join(" ");
    const ageMinutes = row.bookedAgeMinutes;
    const hasAge = Number.isFinite(ageMinutes) && ageMinutes >= 0;
    const hours = hasAge ? Math.floor(ageMinutes / 60) : 0;
    const minutes = hasAge ? Math.floor(ageMinutes % 60) : 0;
    const wrap = { minWidth: 0, whiteSpace: "normal", overflowWrap: "break-word" };
    return h("div", { role: "group", "aria-label": "Booking details", style: { ...box, padding: "5rem", gap: "2rem" } },
        h("div", { style: { ...oneLine, alignItems: "flex-start" } },
            h("strong", { style: { ...wrap, flex: "1 1 0rem" } }, `${recipeLabel(row.resource)} · ${row.from} to ${row.to}`),
            button("Hide details", close, { compact: true })),
        h("span", { style: wrap }, cityBookingStatus(row)),
        h("span", { style: dim }, `Booked out: ${cityBookingTonnes(row.outgoingKg)} t · Booked in: ${cityBookingTonnes(row.incomingKg)} t` +
            (Number.isFinite(row.loadedKg) ? ` · Loaded: ${tons(row.loadedKg)} t` : "")),
        row.queuedKg > 0 && h("span", { style: dim }, `Queued, not loaded: ${tons(row.queuedKg)} t`),
        row.canRemove && row.releaseKg > 0 && h("span", { style: dim }, `Can remove: ${tons(row.releaseKg)} t`),
        row.canRemove && row.retainedKg > 0 && h("span", { style: dim }, `${tons(row.retainedKg)} t stays reserved at the destination.`),
        h("span", { style: dim }, bookingTime ? `Booked: ${bookingTime} (game time)` : "Booking time unknown"),
        hasAge && h("span", { style: dim }, `Age: ${hours ? hours + " h " : ""}${minutes} min (game time)`),
        Number.isFinite(row.firstSeenFrame) && h("span", { style: dim }, `First seen: step ${row.firstSeenFrame}`),
        Number.isFinite(row.lastObservedChangeFrame) && h("span", { style: dim },
            `Last observed change: step ${row.lastObservedChangeFrame}`));
}

function CityBookingReview({ preview, canCommit, commit, cancel }) {
    const checked = policyList(preview.ids).length;
    const target = preview.all ? "Citywide · all goods" : checked ? `${checked} checked ${checked === 1 ? "booking" : "bookings"}`
        : "Selected goods · " + policyList(preview.resources).map(recipeLabel).join(", ");
    const confirmation = preview.all ? "Confirm citywide removal" : checked ? "Confirm checked bookings" : "Confirm selected goods";
    const count = preview.rowCount === 1 ? "booking" : "bookings";
    return h("div", { role: "group", "aria-label": "Review booking removal", style: { ...box, padding: "5rem", gap: "3rem" } },
        h("strong", null, target),
        h("span", null, `${preview.rowCount} ${count} · ${tons(preview.releaseKg)} t can be removed`),
        h("span", { style: dim }, "This removes reservations while keeping loaded freight in place."),
        h("span", { style: dim }, `${preview.protectedCount} protected bookings · ${tons(preview.protectedKg)} t`),
        preview.retainedKg > 0 && h("span", { style: dim },
            `${tons(preview.retainedKg)} t stays reserved at the destinations of partially removed bookings.`),
        h("div", { style: list },
            button("Cancel", cancel, { compact: true }),
            button(confirmation, commit, { compact: true, active: canCommit, disabled: !canCommit })));
}

function CityBookingPanel({ frames, close }) {
    const value = useValue(cityBookingsBinding);
    const state = readPage(value);
    const [selected, setSelected] = React.useState([]);
    const [releasableOnly, setReleasableOnly] = React.useState(false);
    const [checked, setChecked] = React.useState([]);
    const [sort, setSort] = React.useState({ column: null, descending: false });
    const [detailsId, setDetailsId] = React.useState(null);
    const [page, setPage] = React.useState(0);
    const [submittedToken, setSubmittedToken] = React.useState("");
    const goods = [...new Set([...policyList(state.goods), ...selected])];
    const rows = Array.isArray(state.rows) ? state.rows : [];
    const matchingRows = selected.length ? rows.filter(row => selected.includes(row.resource)) : rows;
    const releasableRows = matchingRows.filter(row => row.canRemove);
    const removableCitywide = selected.length ? rows.filter(row => row.canRemove).length : releasableRows.length;
    const matchingGoods = new Set(matchingRows.map(row => row.resource));
    const groupResources = selected.filter(resource => matchingGoods.has(resource));
    const groupLabel = groupResources.length === 1 ? `Remove ${recipeLabel(groupResources[0])} bookings (${releasableRows.length})`
        : groupResources.length ? `Remove bookings for ${groupResources.length} selected goods (${releasableRows.length})`
            : "Remove bookings by goods";
    const filteredRows = releasableOnly ? releasableRows : matchingRows;
    const sortedRows = sort.column ? [...filteredRows].sort((a, b) => compareCityBookingWeights(a, b, sort)) : filteredRows;
    const selectedIds = releasableRows.filter(row => checked.includes(row.id)).map(row => row.id);
    const details = filteredRows.find(row => row.id === detailsId);
    const pages = Math.max(1, Math.ceil(filteredRows.length / cityBookingPageSize));
    const currentPage = Math.min(page, pages - 1);
    const preview = state.preview;
    const result = state.result;
    const ready = state.ready && !state.scanning && state.paused !== false;
    const controlsLocked = !ready || Boolean(preview);

    function choose(resources) {
        setSelected(resources);
        setChecked([]);
        setDetailsId(null);
        setPage(0);
    }

    function changeSort(column) {
        setSort({ column, descending: sort.column === column && !sort.descending });
        setPage(0);
    }

    function toggleReleasableOnly() {
        setReleasableOnly(!releasableOnly);
        setDetailsId(null);
        setPage(0);
    }

    function review(request) {
        setDetailsId(null);
        trigger(stockGroup, "cityBookingsPreview", JSON.stringify(request));
    }

    function commit() {
        setSubmittedToken(state.token);
        setChecked([]);
        trigger(stockGroup, "cityBookingsApply", state.token);
    }

    return h(PanelFrame, { frames, panelKey: "cityBookings", title: "Manage Queues", label: "Manage Queues",
        style: { ...panelStyle, width: "790rem", maxWidth: "92vw", height: "86vh", maxHeight: "86vh",
            padding: "8rem", gap: "4rem", fontSize: "11rem", right: "24rem", zIndex: panelStyle.zIndex + 5 }, close,
        actions: h(React.Fragment, null,
            h("div", { style: oneLine },
                h("span", { style: dim }, ready ? `${filteredRows.length} bookings shown · ${releasableRows.length} removable`
                    : "Pause the game and refresh to view bookings."),
                h("div", { style: list },
                    button("Show removable only", toggleReleasableOnly, { compact: true, active: releasableOnly,
                        pressed: releasableOnly, disabled: controlsLocked }),
                    button("Refresh", () => {
                        setChecked([]);
                        setDetailsId(null);
                        setPage(0);
                        trigger(stockGroup, "cityBookingsRefresh");
                    }, { compact: true, disabled: Boolean(preview || state.scanning) }),
                    button("Export all bookings", () => trigger(stockGroup, "cityBookingsExport"),
                        { compact: true, disabled: controlsLocked }))),
            ready && goods.length > 0 && h("div", { style: { ...list, gap: "3rem" }, role: "group", "aria-label": "Filter goods" },
                button("All goods", () => choose([]), { compact: true, active: !selected.length,
                    pressed: !selected.length, disabled: controlsLocked }),
                goods.map(resource => {
                    const active = selected.includes(resource);
                    return button(recipeLabel(resource), () => choose(active ? selected.filter(item => item !== resource)
                        : [...selected, resource]), { key: resource, active, pressed: active, compact: true, disabled: controlsLocked });
                })),
            ready && rows.length > 0 && h(CityBookingSort, { sort, changeSort, disabled: controlsLocked || !filteredRows.length }),
            state.message && h("span", { role: "status", style: dim }, state.message),
            result && h("div", { role: "status", style: { ...list, gap: "6rem" } },
                h("strong", null, `${result.releasedCount} ${result.releasedCount === 1 ? "booking" : "bookings"} cleared or reduced · ${tons(result.releasedKg)} t removed`),
                ready && Number.isFinite(result.remainingCount) &&
                    h("span", null, `${result.remainingCount} bookings remaining in selection · ${tons(result.remainingKg)} t`)),
            ready && details && h(CityBookingStatus, { row: details, close: () => setDetailsId(null) })),
        tableLabel: "Freight bookings", bodyKey: "city-bookings-rows", bodyStyle: { gap: "0" },
        tableHeader: ready && filteredRows.length > 0 && h(CityBookingHeader, { sort }),
        footer: h(React.Fragment, null,
            preview ? h(CityBookingReview, { preview, commit, cancel: () => trigger(stockGroup, "cityBookingsCancel"),
                canCommit: Boolean(ready && preview.rowCount > 0 && state.token && state.token !== submittedToken) }) :
                h("div", { style: { ...oneLine, flexWrap: "wrap" } },
                    h("div", { style: list },
                        button(`Remove checked bookings (${selectedIds.length})`,
                            () => review({ all: false, resources: [], ids: selectedIds }),
                            { compact: true, disabled: controlsLocked || !selectedIds.length }),
                        button(groupLabel, () => review({ all: false, resources: groupResources }),
                            { compact: true, disabled: controlsLocked || !groupResources.length || !releasableRows.length }),
                        button(`Remove citywide (${removableCitywide})`, () => review({ all: true, resources: [] }),
                            { compact: true, title: "All goods across the city, including goods hidden by the current filter",
                                disabled: controlsLocked || removableCitywide === 0 })),
                    ready && pages > 1 && h("div", { style: { ...oneLine, gap: "4rem" } },
                        button("Previous", () => setPage(currentPage - 1), { compact: true, disabled: currentPage === 0 }),
                        h("span", null, `Page ${currentPage + 1} of ${pages}`),
                        button("Next", () => setPage(currentPage + 1), { compact: true, disabled: currentPage + 1 === pages })))) },
        ready && !filteredRows.length && h("span", { style: dim },
            releasableOnly ? "No removable bookings in the selection." : "No bookings in the selection."),
        ready && sortedRows.slice(currentPage * cityBookingPageSize, (currentPage + 1) * cityBookingPageSize).map(row =>
            h(CityBookingRow, { key: row.id, row, locked: controlsLocked, checked: selectedIds.includes(row.id),
                toggle: () => setChecked(checked.includes(row.id) ? checked.filter(id => id !== row.id) : [...checked, row.id]),
                showStatus: () => setDetailsId(detailsId === row.id ? null : row.id), statusOpen: detailsId === row.id })));
}

function Cargo3() {
    const [filesOpen, setFilesOpen] = React.useState(false);
    const [cityBookingsOpen, setCityBookingsOpen] = React.useState(false);
    const frames = useMovablePanels();
    const value = useValue(pageBinding);
    const policy = readPage(useValue(policyBinding));
    const district = readPage(useValue(districtBinding));
    const buildingCopy = readPage(useValue(buildingCopyBinding));
    const incoming = readPage(value);
    const lastPage = React.useRef(null);
    const previous = lastPage.current;
    const sameBuilding = previous && previous.id === incoming.id && previous.worldSequence === incoming.worldSequence;
    const sameResource = sameBuilding && previous.goods === incoming.goods && previous.revision === incoming.revision;
    if (!incoming.id) lastPage.current = null;
    else if (incoming.hasRule) lastPage.current = incoming;
    const state = incoming.id ? {
        ...incoming,
        rule: incoming.hasRule ? incoming.rule : (sameResource ? previous.rule : null),
        ruleReady: incoming.hasRule || sameResource,
        goodsOverview: incoming.hasRule ? incoming.goodsOverview : (sameBuilding ? previous.goodsOverview : null),
        inventory: incoming.inventory ?? (sameBuilding ? previous.inventory : null)
    } : null;
    const showFiles = policy.open && policy.policyToolsEnabled && filesOpen;
    const showQueues = policy.open && cityBookingsOpen;
    React.useEffect(() => {
        if (!policy.open || !policy.policyToolsEnabled) setFilesOpen(false);
    }, [policy.open, policy.policyToolsEnabled]);
    const closeCityBookings = () => {
        setCityBookingsOpen(false);
        trigger(stockGroup, "cityBookingsClose");
    };
    React.useEffect(() => {
        if (!policy.open && cityBookingsOpen) closeCityBookings();
    }, [policy.open, cityBookingsOpen]);
    return h(React.Fragment, null,
        toolbarButton(() => {
            setFilesOpen(false);
            if (cityBookingsOpen) closeCityBookings();
            if (district.open) { run("districtClose"); return; }
            if (buildingCopy.open) { run("buildingCopyClose"); return; }
            if (!policy.open && state?.pick) run("pick", "");
            run(policy.open ? "policyClose" : "policyOpen");
        }, Boolean(state || policy.open || district.open || buildingCopy.open)),
        district.open && h(DistrictPolicyPanel, { state: district, frames }),
        buildingCopy.open && h(BuildingCopyPanel, { state: buildingCopy, frames }),
        showQueues ? h(CityBookingPanel, { frames, close: closeCityBookings }) :
            showFiles ? h(PolicyTools, { state: policy, frames, close: () => setFilesOpen(false) }) :
                policy.open && h(MainPanel, { state: policy, frames,
                    showFiles: () => { setFilesOpen(true); run("policyBrowse"); },
                    showQueues: () => { setCityBookingsOpen(true); trigger(stockGroup, "cityBookingsRefresh"); } }),
        state && !policy.open && h(isStorage(state.role) ? StorageBuildingPanel : BuildingPanel, {
            key: state.id + "|" + state.worldSequence, state, frames }));
}

export default function register(moduleRegistry) {
    moduleRegistry.append("GameTopLeft", Cargo3);
    moduleRegistry.extend(
        "game-ui/game/components/selected-info-panel/selected-info-sections/selected-info-sections.tsx",
        "selectedInfoSectionComponents", sections => {
            sections["Cargo3.Briar.UiSection"] = PropertySection;
            return sections;
        });
}
