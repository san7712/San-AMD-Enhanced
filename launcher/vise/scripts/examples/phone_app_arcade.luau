--!strict
-- Phone App + Live Canvas Showcase (`scripts/examples/phone_app_arcade.luau`)
-- Demonstrates both custom phone app tiers inside GTA VI's phone screen rect:
--   1. Native-styled phone app launcher (`require("phone_app")`) with settings
--      rows and an in-app "Uninstall App" option persisted in `vise.storage`.
--   2. High-speed 60+ FPS streaming RGBA8 pixel framebuffer (`vise.ui.canvas_*`)
--      running a live animated plasma + bouncing sprite directly inside the phone.
--
-- Requires `enable_overlay = true` in vise.ini (it is false by default).
-- Without it nothing is drawn.
--
-- Controls:
--   F9          Toggle app open/closed (or re-install if previously uninstalled)
--   UP / DOWN   Navigate launcher rows (or move paddle in Arcade mode)
--   ENTER / A   Launch / toggle selected row
--   BKSP / B    Return from Arcade canvas to launcher, or close app

local PhoneApp = require("phone_app")

local CANVAS_W = 128
local CANVAS_H = 192
local SPEEDS = { "1x", "2x", "4x" }
local SPEED_MULT = { 1.0, 2.0, 4.0 }

local phone_app_id: number? = nil
local mode: "launcher" | "arcade" = "launcher"
local follow_phone = vise.storage.get("follow_phone") == true
local speed_idx = if type(vise.storage.get("speed_idx")) == "number"
    then math.clamp(math.floor(vise.storage.get("speed_idx") :: number), 1, #SPEEDS)
    else 1
local installed = vise.storage.get("uninstalled") ~= true

if not vise.ui.available() then
    vise.log("Vice Arcade: nothing will be drawn; set enable_overlay = true in vise.ini")
end

local canvas = PhoneApp.create_canvas(CANVAS_W, CANVAS_H)

local sim_time = 0.0
local ball_x = 64.0
local ball_y = 96.0
local ball_vx = 68.0
local ball_vy = 84.0

local function unregister_grid_app()
    if phone_app_id ~= nil and type(vise.gameui) == "table" and type(vise.gameui.phone) == "table" then
        vise.gameui.phone.app_remove(phone_app_id)
    end
    phone_app_id = nil
end

-- Declared first so the callbacks below can refer to it.
local app: PhoneApp.AppInstance
app = PhoneApp.create_app({
    id = "vice_arcade",
    title = "Vice Arcade",
    subtitle = "Live Canvas + Phone App Demo",
    uninstallable = true,
    on_uninstall = function()
        installed = false
        vise.storage.set("uninstalled", true)
        unregister_grid_app()
        vise.log("Vice Arcade uninstalled (press F9 to reinstall)")
    end,
    on_back = function()
        if mode == "arcade" then
            mode = "launcher"
        else
            app.visible = false
        end
    end,
    rows = {
        { kind = "header", label = "Modes" },
        {
            kind = "action",
            label = "Launch Live Canvas",
            detail = "128x192",
            on_select = function()
                mode = "arcade"
            end,
        },
        { kind = "header", label = "Options" },
        {
            kind = "toggle",
            label = "Auto-Open With Phone",
            value = follow_phone,
            on_change = function(v: any)
                follow_phone = v == true
                vise.storage.set("follow_phone", follow_phone)
            end,
        },
        {
            kind = "choice",
            label = "Canvas Speed",
            choices = SPEEDS,
            value = speed_idx,
            on_change = function(v: any)
                speed_idx = math.clamp(math.floor(v :: number), 1, #SPEEDS)
                vise.storage.set("speed_idx", speed_idx)
            end,
        },
        { kind = "info", label = "F9 toggles preview anytime" },
    },
})

app.installed = installed

local function render_arcade_frame(dt: number)
    if canvas == nil or not canvas:is_valid() then
        return
    end
    local mult = SPEED_MULT[speed_idx] or 1.0
    sim_time += dt * mult

    ball_x += ball_vx * dt * mult
    ball_y += ball_vy * dt * mult
    if ball_x < 10 then
        ball_x = 10
        ball_vx = math.abs(ball_vx)
    elseif ball_x > CANVAS_W - 10 then
        ball_x = CANVAS_W - 10
        ball_vx = -math.abs(ball_vx)
    end
    if ball_y < 10 then
        ball_y = 10
        ball_vy = math.abs(ball_vy)
    elseif ball_y > CANVAS_H - 10 then
        ball_y = CANVAS_H - 10
        ball_vy = -math.abs(ball_vy)
    end

    local buf = canvas.pixels
    local t = sim_time * 2.2
    -- Plasma in 2x2 blocks: one loop step per pixel would exceed the execution budget.
    for py = 0, CANVAS_H - 1, 2 do
        local fy = py / CANVAS_H
        local row_base = py * CANVAS_W
        local wave_y = math.sin(fy * 6.0 + t)
        for px = 0, CANVAS_W - 1, 2 do
            local fx = px / CANVAS_W
            local wave = math.sin(fx * 6.0 + t * 0.8) + wave_y
            local r = math.floor(110 + 95 * math.sin(wave + 0.4))
            local g = math.floor(38 + 42 * math.cos(wave * 1.2 + fy * 3.0))
            local b = math.floor(135 + 100 * math.cos(wave - 0.6))
            local packed = bit32.bor(
                math.clamp(r, 0, 255),
                bit32.lshift(math.clamp(g, 0, 255), 8),
                bit32.lshift(math.clamp(b, 0, 255), 16),
                0xFF000000
            )
            buffer.writeu32(buf, (row_base + px) * 4, packed)
            buffer.writeu32(buf, (row_base + px + 1) * 4, packed)
        end
        buffer.copy(buf, (row_base + CANVAS_W) * 4, buf, row_base * 4, CANVAS_W * 4)
    end

    canvas:fill_rect(ball_x - 8, ball_y - 8, 16, 16, 255, 244, 140, 255)
    canvas:fill_rect(ball_x - 4, ball_y - 4, 8, 8, 255, 80, 150, 255)
    canvas:present()
end

local registered_once = false

vise.on_tick(function(dt: number)
    if not registered_once and installed and type(vise.gameui) == "table" and vise.gameui.available() then
        registered_once = true
        local key = vise.gameui.picture_load("examples/ui_kit_examples/icon_star.png")
        if type(key) == "string" then
            local id = vise.gameui.phone.app_add("vice_arcade", "Arcade", key)
            if type(id) == "number" then
                phone_app_id = id
            end
        end
    end

    if vise.input.just_pressed("F9") then
        if not app.installed then
            app.installed = true
            installed = true
            vise.storage.set("uninstalled", false)
            app.visible = true
            mode = "launcher"
            vise.log("Vice Arcade reinstalled")
        else
            app.visible = not app.visible
            if app.visible then
                mode = "launcher"
            end
        end
    end

    if follow_phone and app.installed and type(vise.gameui) == "table" and type(vise.gameui.phone) == "table" then
        app.visible = vise.gameui.phone.is_open()
    end

    if app.visible and app.installed then
        if mode == "arcade" then
            if vise.input.just_pressed("BACKSPACE") or vise.input.pad_just_pressed("B") then
                mode = "launcher"
            else
                render_arcade_frame(dt)
            end
        else
            app:handle_input()
        end
    end
end)

vise.ui.on_hud(function()
    if not app.visible or not app.installed then
        return
    end
    if mode == "arcade" and canvas ~= nil and canvas:is_valid() then
        app:draw(function(bx: number, by: number, bw: number, bh: number)
            canvas:draw(bx, by, bw, bh)
            vise.ui.draw_text(bx + 8, by + 6, "LIVE RGBA8 CANVAS", 1.0, 1.0, 1.0, 0.92)
        end)
    else
        app:draw()
    end
end)

vise.on_unload(function()
    if canvas ~= nil then
        canvas:destroy()
    end
    unregister_grid_app()
end)
