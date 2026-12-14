--!strict
-- GameUI demo: try every surface the framework knows about.
--
-- Open the demo from F4 or press F7 for directions.  Every action logs
-- PASS / SKIP / FAIL and the reason; native-only surfaces say "native bridge
-- not installed" until the native GameUI bridge is in the build.  Nothing is
-- faked.
--
-- Assets used by the image/sound actions:
--   scripts/examples/game_ui_demo/icon.png
--   scripts/examples/game_ui_demo/wallpaper.png
--   scripts/examples/game_ui_demo/wallpaper_blurred.png
--   scripts/examples/game_ui_demo/click.wav

local GameUI = require("game_ui")
local okBridge, MenuBridge = pcall(require, "menu_bridge")
local bridge: any = nil
local BLIP_SPRITES = require("game_ui_sprites")

local function log(message: string)
    vise.log("game_ui_demo: " .. message)
end

local function result(name: string, ok: any, err: any)
    local state = if ok == true or (type(ok) == "number" and ok > 0) then "PASS" else "SKIP/FAIL"
    local suffix = if err ~= nil then " - " .. tostring(err)
        elseif state == "SKIP/FAIL" then " - (no reason)"
        else ""
    log(string.format("%-18s %s%s", name, state, suffix))
end

local function capability(name: string): string
    local value = GameUI.capabilities[name]
    return if value == nil or value == false then "false" else tostring(value)
end

local function report_capabilities()
    local keys = {
        "hint", "notice", "prompt", "group", "menu", "ask", "page", "movie", "hud",
        "phone", "pause", "settings", "radio", "blip", "map", "label", "image", "sound",
        "notice_kinds", "phone_apps", "phone_reminders", "phone_messages", "phone_feed",
        "phone_wallpaper", "phone_pictures", "pause_rows", "settings_rows", "radio_stations",
    }
    -- The log allows 16 lines and 256 bytes each per tick, so report in chunks
    -- instead of one line per surface.
    local line: { string } = {}
    for _, key in ipairs(keys) do
        line[#line + 1] = string.format("%s=%s", key, capability(key))
        if #line == 7 then
            log("capability " .. table.concat(line, " "))
            line = {}
        end
    end
    if #line > 0 then
        log("capability " .. table.concat(line, " "))
    end
end

local function player_ped(): string?
    if not vise.native.available() then
        return nil
    end
    local ok, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
    if ok and vise.native.handle_valid(ped) then
        return ped
    end
    return nil
end

local function player_pos(): (number?, number?, number?)
    local ped = player_ped()
    if ped == nil then
        return nil, nil, nil
    end
    local ok, x, y, z = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", ped, true)
    if ok then
        return x, y, z
    end
    return nil, nil, nil
end

local active_prompt: any = nil
local label_set = false
local image_until = 0.0
local settings_section_id: number? = nil
local map_until = 0.0
local map_ids: { number } = {}
local TOUR_COLUMNS = 40
local TOUR_SPACING = 25
local TOUR_CHUNK = 50
local tour_active = false
local tour_next = 1
local tour_rows = 0
local catalog_ok = 0
local tour_x = 0.0
local tour_y = 0.0
local tour_z = 0.0

local function close_prompt()
    if active_prompt ~= nil then
        pcall(active_prompt.remove, active_prompt)
        active_prompt = nil
    end
end

local function clear_demo_blips()
    tour_active = false
    tour_next = 1
    for _, id in ipairs(map_ids) do
        GameUI.map.remove_blip(id)
    end
    map_ids = {}
    map_until = 0.0
end

local function close_all()
    close_prompt()
    GameUI.close_all()
    clear_demo_blips()
    if label_set then
        GameUI.clear_label("INTERACT_OPEN")
        label_set = false
    end
    settings_section_id = nil
    image_until = 0.0
end

local function demo_hint()
    local id, err = GameUI.hint("GAMEUI DEMO", "This is the title's own hint box.")
    result("hint", id, err)
end

local function demo_notice(kind: string)
    local opts: any = nil
    if kind == "card" then
        opts = { seconds = 5, picture = "examples/game_ui_demo/icon.png" }
    elseif kind == "choice" then
        opts = {
            seconds = 8,
            answers = { "Option A", "Option B" },
            on_answer = function(slot: number)
                log("choice selected: " .. tostring(slot))
                GameUI.hint("GAMEUI DEMO", if slot == 1 then "Option A" else "Option B")
            end,
        }
    end
    local id, err = GameUI.notice(kind, "GAMEUI " .. string.upper(kind), "Posted by the GameUI demo.", opts)
    result("notice " .. kind, id, err)
end

local function demo_prompt()
    close_prompt()
    local ped = player_ped()
    local handle, err
    if ped ~= nil then
        handle, err = GameUI.prompt_on(ped, "GAMEUI DEMO", { 0, 0, 1 }, function()
            result("prompt press", true)
            GameUI.hint("GAMEUI DEMO", "The interaction prompt was pressed.")
        end)
    else
        local x, y, z = player_pos()
        if x == nil or y == nil or z == nil then
            result("prompt", false, "player position unavailable")
            return
        end
        handle, err = GameUI.prompt_at(x, y, z + 1, "GAMEUI DEMO", function()
            result("prompt press", true)
            GameUI.hint("GAMEUI DEMO", "The interaction prompt was pressed.")
        end)
    end
    active_prompt = handle
    result("prompt", handle ~= nil, err)
end

local function demo_ask()
    local ok, err = GameUI.ask({
        title = "GAMEUI DEMO",
        body = "Pick a row. The list is the title's own.",
        options = { "First", "Second", { text = "Greyed", enabled = false }, "Leave" },
        on_select = function(index: number, label: any)
            result("ask select", index > 0, "row " .. tostring(index) .. " = " .. tostring(label))
            GameUI.hint("GAMEUI DEMO", "You picked row " .. tostring(index) .. ".")
        end,
        on_cancel = function()
            result("ask cancel", true)
        end,
    })
    result("ask", ok, err)
end

local function demo_group()
    local handle, err = GameUI.group({
        heading = "GAMEUI DEMO",
        options = {
            { text = "Say hello", on_select = function() result("group select", true) end },
            { text = "Leave", on_select = function() result("group leave", true) end },
        },
    })
    result("group", handle ~= nil, err)
end

local function demo_page()
    local id, err = GameUI.page({
        id = "game_ui_demo",
        title = "GAMEUI DEMO",
        body = "A page of ours on the title's alert screen.",
        buttons = { "Continue", "Close" },
        background = 6,
        on_button = function(slot: number)
            result("page button", true, "slot " .. tostring(slot))
        end,
    })
    result("page", id, err)
end

local function demo_movie()
    local id, err = GameUI.movie({ name = "game_ui_demo", x = 0.1, y = 0.1, w = 0.8, h = 0.8 })
    result("movie", id, err)
end

local function demo_hud()
    local id, err = GameUI.hud.show("toast", "GAMEUI HUD", "A HUD message type.")
    result("hud toast", id, err)
end

local function demo_phone_app()
    local id, err = GameUI.phone.app({ id = "game_ui_demo", label = "GameUI Demo", icon = "examples/game_ui_demo/icon.png" })
    result("phone app", id, err)
    -- The native add queues the app while the phone is closed or its grid is
    -- full; it lands at the next grid clear. Only say so when the add was
    -- accepted; a failure keeps its reason in the log.
    if id ~= nil then
        GameUI.hint("GAMEUI DEMO", "Phone app queued. Close and reopen the phone to see it.")
    end
end

local function demo_phone_reminder()
    local id, err = GameUI.phone.reminder({ title = "GameUI Demo", body = "A reminder from the demo." })
    result("phone reminder", id, err)
end

local function demo_phone_message()
    local id, err = GameUI.phone.message({ conversation = "GameUI", sender = "Demo", body = "A WhatUp message." })
    result("phone message", id, err)
end

local function demo_phone_post()
    local id, err = GameUI.phone.post({ author = "GameUI Demo", body = "A social post.", picture = "examples/game_ui_demo/icon.png" })
    result("phone post", id, err)
end

local function demo_phone_wallpaper()
    -- Load the blurred copy from its own file first (the picture cache is keyed
    -- by path), then the main wallpaper under the stock asset name.
    if type(vise.gameui) == "table" and type(vise.gameui.picture_load) == "function" then
        vise.gameui.picture_load("examples/game_ui_demo/wallpaper_blurred.png",
            "phone_home_background_01_blurred")
    end
    local ok, err = GameUI.phone.wallpaper({
        path = "examples/game_ui_demo/wallpaper.png",
        name = "phone_home_background_01",
    })
    result("phone wallpaper", ok, err)
end

local function demo_phone_picture()
    local id, err = GameUI.phone.picture({ path = "examples/game_ui_demo/icon.png", name = "GameUI Demo" })
    result("phone picture", id, err)
end

-- Log every phone call at the native table, plus the reported capabilities and
-- the core status line, so a failing surface says why.
local function demo_phone_probe()
    local engine = if type(vise.gameui) == "table" then vise.gameui else nil
    local available = engine ~= nil and type(engine.available) == "function" and engine.available()
    log("phone probe: available=" .. tostring(available))
    if engine ~= nil and type(engine.status) == "function" then
        log("phone probe status: " .. tostring(engine.status()))
    end
    log(string.format(
        "phone probe caps: phone=%s apps=%s reminders=%s messages=%s feed=%s wallpaper=%s pictures=%s",
        capability("phone"), capability("phone_apps"), capability("phone_reminders"),
        capability("phone_messages"), capability("phone_feed"), capability("phone_wallpaper"),
        capability("phone_pictures")))
    local phone = if engine ~= nil then engine.phone else nil
    if type(phone) ~= "table" then
        log("phone probe: vise.gameui.phone missing")
        return
    end
    local function probe(name: string, f: any, ...)
        if type(f) ~= "function" then
            log("phone probe " .. name .. ": missing")
            return
        end
        local ok, a, b = pcall(f, ...)
        log(string.format("phone probe %s: ok=%s a=%s (%s) b=%s (%s)",
            name, tostring(ok), tostring(a), type(a), tostring(b), type(b)))
    end
    probe("app_add", phone.app_add, "game_ui_demo", "GameUI Demo", nil)
    probe("reminder_add", phone.reminder_add, "GameUI Demo", "A reminder from the demo.")
    probe("message_send", phone.message_send, "GameUI", "A WhatUp message.")
    probe("feed_post", phone.feed_post, "GameUI Demo", "A social post.", nil)
    probe("wallpaper_set", phone.wallpaper_set, "0x1")
    probe("picture_set", phone.picture_set, "0x1")
end

local function demo_pause_row()
    local id, err = GameUI.pause.row({ text = "GameUI Demo" })
    result("pause row", id, err)
end

local function demo_settings()
    if settings_section_id == nil then
        local section, section_err = GameUI.settings.section({ title = "GameUI Demo" })
        result("settings section", section, section_err)
        if type(section) ~= "number" then
            return
        end
        settings_section_id = section
    end
    local id, err = GameUI.settings.row({
        section = settings_section_id,
        label = "GameUI Demo",
        kind = "toggle",
        value = false,
        on_change = function(value: boolean) result("settings change", true, tostring(value)) end,
    })
    result("settings row", id, err)
end

local function demo_radio_add()
    local id, err = GameUI.radio.add_station({ name = "GameUI Demo", genre = 0, icon = "examples/game_ui_demo/icon.png" })
    result("radio station", id, err)
    if type(id) ~= "number" or id <= 0 then
        return
    end
    GameUI.hint("GAMEUI DEMO", "Radio station added. Open the radio wheel and cycle to the end.")
    -- The registry slot keeps the stock WKTT key; relabel that hash so the
    -- station shows our name instead of WKTT.
    local label_ok, label_err = GameUI.set_label(0x8AA15692, "GameUI Demo")
    result("radio label", label_ok, label_err)
    local ok, tile_err = GameUI.radio.set_tile(id, { picture = "examples/game_ui_demo/icon.png", label = "GameUI Demo" })
    result("radio tile", ok, tile_err)
end

local function demo_blip()
    local x, y, z = player_pos()
    if x == nil then
        result("blip", false, "player position unavailable")
        return
    end
    local id, err = GameUI.blip({ coords = { x, y, z }, color = vise.joaat("COLOR_YELLOW") })
    result("blip", id, err)
end

local function demo_label()
    local ok, err = GameUI.set_label("INTERACT_OPEN", "GAMEUI OPEN")
    label_set = ok == true
    result("label", ok, err)
end

-- Every sprite hash observed on live game blips (the generated
-- game_ui_sprites module), drawn on the waypoint style so the full map shows
-- them. Laid out in a 25 m grid centered 3 km west. Spawned in chunks from the
-- tick to stay inside the Luau execution budget.
local STYLE_WAYPOINT = 0x85C4987B
local function spawn_tour_chunk()
    local count = #BLIP_SPRITES
    local last = math.min(tour_next + TOUR_CHUNK - 1, count)
    for i = tour_next, last do
        local sprite = BLIP_SPRITES[i]
        local column = (i - 1) % TOUR_COLUMNS
        local row = math.floor((i - 1) / TOUR_COLUMNS)
        local id = GameUI.map.blip({
            x = tour_x + (column - (TOUR_COLUMNS - 1) / 2) * TOUR_SPACING,
            y = tour_y + (row - (tour_rows - 1) / 2) * TOUR_SPACING,
            z = tour_z,
        }, { style = STYLE_WAYPOINT, sprite = sprite })
        if id ~= nil then
            map_ids[#map_ids + 1] = id
            catalog_ok += 1
        end
    end
    tour_next = last + 1
    if tour_next > count then
        tour_active = false
        local open_ok, open_err = GameUI.map.open()
        log(string.format("map sprites: %d of %d created; open: %s",
            catalog_ok, count, tostring(open_ok)))
        log("map open: " .. tostring(open_err))
        if catalog_ok == 0 then
            GameUI.hud.show("toast", "GAMEUI MAP", "Map blips are not available in this build.")
            return
        end
        map_until = 60.0
        GameUI.hud.show("toast", "GAMEUI MAP", string.format(
            "%d sprite icons, 25 m grid, for 60 s.", catalog_ok))
    end
end

local function demo_map()
    log("map action invoked")
    local x, y, z = player_pos()
    if x == nil then
        result("map sprites", false, "player position unavailable")
        return
    end
    clear_demo_blips()
    tour_x = x - 3000
    tour_y = y
    tour_z = z
    tour_rows = math.ceil(#BLIP_SPRITES / TOUR_COLUMNS)
    tour_next = 1
    catalog_ok = 0
    tour_active = true
    -- Reference: the game's own compass-east style+sprite pair.
    local ref = GameUI.map.blip({ x = tour_x, y = tour_y, z = tour_z },
        { style = 0xD9819535, sprite = 0xB1974EAE })
    if ref ~= nil then
        map_ids[#map_ids + 1] = ref
    end
end

local function demo_image()
    image_until = 5.0
    log("image: drawing examples/game_ui_demo/icon.png for 5 s")
    if type(vise.timer) == "table" and type(vise.timer.after) == "function" then
        vise.timer.after(5000, function()
            image_until = 0.0
        end)
    end
end

local function demo_sound()
    local ok = GameUI.sound("examples/game_ui_demo/click.wav")
    result("sound", ok)
end

local function demo_radio_read()
    local station, station_err = GameUI.radio.station()
    local genre, genre_err = GameUI.radio.genre()
    result("radio station read", station, station_err)
    result("radio genre read", genre, genre_err)
end

local function self_test()
    report_capabilities()
    demo_hint()
    demo_prompt()
    demo_blip()
    demo_label()
    demo_radio_read()
    demo_sound()
    demo_image()
end

local function close_everything()
    close_all()
    result("close all", true)
end

-- Game list demo menus -------------------------------------------------------
-- The title has one list; each pick closes it and the callback may open the
-- next page. No menu_bridge page, so this does not replace another mod's
-- custom VISE-menu page.
local open_main: any = nil

local function open_list(title: string, rows: { any }, on_select: (number) -> ())
    local ok, err = GameUI.menu(rows, {
        on_select = function(index: number, _label: any)
            on_select(index)
        end,
    })
    if not ok then
        result("menu " .. title, false, err)
    end
end

local function open_basics()
    open_list("Basics", {
        "Hint box", "Ask / list page", "Prompt on player", "Minimap blip",
        "Text label", "Radio read", "Overlay image", "Sound", "Back",
    }, function(index: number)
        if index == 1 then demo_hint()
        elseif index == 2 then demo_ask()
        elseif index == 3 then demo_prompt()
        elseif index == 4 then demo_blip()
        elseif index == 5 then demo_label()
        elseif index == 6 then demo_radio_read()
        elseif index == 7 then demo_image()
        elseif index == 8 then demo_sound()
        elseif index == 9 then open_main()
        end
    end)
end

local function open_notices()
    open_list("Notice kinds", {
        "Tip", "Toast", "Banner", "Big", "Card", "Choice", "Back",
    }, function(index: number)
        local kinds = { "tip", "toast", "banner", "big", "card", "choice" }
        if index >= 1 and index <= #kinds then
            demo_notice(kinds[index])
        elseif index == 7 then
            open_main()
        end
    end)
end

local function open_native_ui()
    open_list("HUD / group / page", {
        "HUD toast", "Interaction group", "Own page", "Own movie", "Back",
    }, function(index: number)
        if index == 1 then demo_hud()
        elseif index == 2 then demo_group()
        elseif index == 3 then demo_page()
        elseif index == 4 then demo_movie()
        elseif index == 5 then open_main()
        end
    end)
end

local function open_phone()
    open_list("Phone", {
        "App", "Reminder", "WhatUp message", "Feed post", "Wallpaper", "Picture",
        "Probe (log every phone call)", "Back",
    }, function(index: number)
        if index == 1 then demo_phone_app()
        elseif index == 2 then demo_phone_reminder()
        elseif index == 3 then demo_phone_message()
        elseif index == 4 then demo_phone_post()
        elseif index == 5 then demo_phone_wallpaper()
        elseif index == 6 then demo_phone_picture()
        elseif index == 7 then demo_phone_probe()
        elseif index == 8 then open_main()
        end
    end)
end

local function open_world_ui()
    open_list("Pause / Settings / radio", {
        "Add radio station", "Radio read (current station)", "Pause row",
        "Settings section + row", "Back",
    }, function(index: number)
        if index == 1 then demo_radio_add()
        elseif index == 2 then demo_radio_read()
        elseif index == 3 then demo_pause_row()
        elseif index == 4 then demo_settings()
        elseif index == 5 then open_main()
        end
    end)
end

open_main = function()
    open_list("GameUI Demo", {
        "Capabilities", "Basics", "Notice kinds", "HUD / group / page",
        "Phone", "Pause / Settings / radio", "Add radio station", "Map blips",
        "Run self-test", "Close everything",
    }, function(index: number)
        if index == 1 then report_capabilities()
        elseif index == 2 then open_basics()
        elseif index == 3 then open_notices()
        elseif index == 4 then open_native_ui()
        elseif index == 5 then open_phone()
        elseif index == 6 then open_world_ui()
        elseif index == 7 then demo_radio_add()
        elseif index == 8 then demo_map()
        elseif index == 9 then self_test()
        elseif index == 10 then close_everything()
        end
    end)
end

if okBridge then
    -- One flat page in the VISE menu: every action in a single scrollable list,
    -- no nested titles. Actions run on the script thread from bridge:poll().
    bridge = MenuBridge.new()
    local page = bridge:add_menu("game_ui_demo", "GameUI Demo",
        "Every GameUI action, one level.")
    page:add_action("caps", "Capabilities", "Log every surface state.", report_capabilities)
    page:add_action("hint", "Hint box", "The title's own hint box.", demo_hint)
    page:add_action("ask", "Ask / list page", "The title's list menu.", demo_ask)
    page:add_action("prompt", "Prompt on player", "An interaction prompt.", demo_prompt)
    page:add_action("tip", "Notice: tip", "HUD type 4.", function() demo_notice("tip") end)
    page:add_action("toast", "Notice: toast", "HUD type 11.", function() demo_notice("toast") end)
    page:add_action("banner", "Notice: banner", "HUD type 0.", function() demo_notice("banner") end)
    page:add_action("big", "Notice: big", "HUD type 1.", function() demo_notice("big") end)
    page:add_action("card", "Notice: card", "HUD type 12 with a picture.", function() demo_notice("card") end)
    page:add_action("choice", "Notice: choice", "HUD type 7 with answers.", function() demo_notice("choice") end)
    page:add_action("hud", "HUD toast", "The HUD message manager.", demo_hud)
    page:add_action("group", "Interaction group", "Show two prompts at the player.", demo_group)
    page:add_action("page", "Own page", "The title's alert screen.", demo_page)
    page:add_action("movie", "Own movie", "A Scaleform movie page.", demo_movie)
    page:add_action("phone_app", "Phone: app", "Add a grid app.", demo_phone_app)
    page:add_action("phone_reminder", "Phone: reminder", "Add a reminder.", demo_phone_reminder)
    page:add_action("phone_message", "Phone: WhatUp message", "Send a message.", demo_phone_message)
    page:add_action("phone_post", "Phone: feed post", "Add a feed post.", demo_phone_post)
    page:add_action("phone_wallpaper", "Phone: wallpaper", "Set the wallpaper.", demo_phone_wallpaper)
    page:add_action("phone_picture", "Phone: picture", "Add a phone picture.", demo_phone_picture)
    page:add_action("phone_probe", "Phone: probe", "Log every phone call.", demo_phone_probe)
    page:add_action("pause", "Pause row", "Add a pause-menu row.", demo_pause_row)
    page:add_action("settings", "Settings section + row", "Add a Settings section and row.", demo_settings)
    page:add_action("radio_add", "Radio: add station", "Add a station to the wheel.", demo_radio_add)
    page:add_action("radio_read", "Radio: read current", "Read the current station.", demo_radio_read)
    page:add_action("map", "Map blips", "Add map POIs near the player.", demo_map)
    page:add_action("blip", "Minimap blip", "Add a blip at the player.", demo_blip)
    page:add_action("label", "Text label", "Set INTERACT_OPEN.", demo_label)
    page:add_action("image", "Overlay image", "Draw the demo icon for 5 s.", demo_image)
    page:add_action("sound", "Sound", "Play the demo click.", demo_sound)
    page:add_action("selftest", "Run self-test", "The non-blocking subset.", self_test)
    page:add_action("close", "Close everything", "Remove the demo's prompts, menu and blips.", close_everything)
    bridge:sync(true)
else
    log("menu_bridge unavailable; F7 opens the title list")
end

if type(vise.on_unload) == "function" then
    vise.on_unload(function(reason: string)
        if reason ~= "shutdown" then
            close_all()
        end
    end)
end

vise.on_tick(function(_dt: number)
    GameUI.update()
    if bridge ~= nil then
        bridge:poll()
    end
    if tour_active then
        spawn_tour_chunk()
    end
    if image_until > 0.0 then
        image_until = math.max(0.0, image_until - _dt)
    end
    if map_until > 0.0 then
        map_until = math.max(0.0, map_until - _dt)
        if map_until == 0.0 then
            clear_demo_blips()
            log("map blips cleared")
        end
    end
    if vise.input.just_pressed("F7") then
        if okBridge then
            log("GameUI Demo: open VISE Menu (F4) -> Extensions & Custom Menus -> GameUI Demo")
            GameUI.hint("GAMEUI DEMO", "Use F4 -> Extensions & Custom Menus -> GameUI Demo.")
        elseif GameUI.is_menu_open() then
            -- No VISE-menu bridge: keep the title-list demo reachable.
            GameUI.close_menu()
        else
            open_main()
        end
    end
end)

vise.ui.on_hud(function()
    if image_until > 0.0 then
        GameUI.image("examples/game_ui_demo/icon.png", 80, 80, 128, 128, 1, 1, 1, 1)
    end
end)

log("loaded; press F7 for the GameUI demo")
