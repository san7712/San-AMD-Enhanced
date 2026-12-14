-- VISE Starter Pack: Cinematic Freecam
-- Smooth 6-DoF camera flight with damping, roll control, FOV zoom, and instant teleport.
--
-- Controls (active while Freecam is enabled):
--   F7            : Toggle Freecam ON / OFF (cleanly destroys & restores camera)
--   W / S         : Fly forward / backward
--   A / D         : Strafe left / right
--   Space / Ctrl  : Ascend / descend
--   Left Shift    : Speed boost (3.0x)
--   Arrow Keys    : Look (pitch & yaw)
--   Q / E         : Roll left / right (hold Left Alt + Q/E to decrease/increase speed)
--   Z / C         : Zoom FOV in / out
--   R             : Reset roll and FOV to defaults
--   T             : Teleport player (or current vehicle) to camera & exit Freecam
--
-- Threading pattern:
--   All vise.native.call invocations run strictly inside vise.on_tick.
--   UI callbacks (vise.ui.on_menu / vise.ui.on_hud) only read state and queue flags.
--
-- Cross-script Event Bus contract:
--   Listens to "vise.mods.restore_all" -> destroys scripted camera, clears focus, and restores ped

local VK_SHIFT = 0x10
local VK_CONTROL = 0x11
local VK_MENU = 0x12 -- Alt
local VK_SPACE = 0x20
local VK_LEFT = 0x25
local VK_UP = 0x26
local VK_RIGHT = 0x27
local VK_DOWN = 0x28
local VK_A = 0x41
local VK_C = 0x43
local VK_D = 0x44
local VK_E = 0x45
local VK_Q = 0x51
local VK_R = 0x52
local VK_S = 0x53
local VK_T = 0x54
local VK_W = 0x57
local VK_Z = 0x5A
local VK_F7 = 0x76

local DEFAULT_CAM_HASH = vise.joaat("DEFAULT_SCRIPTED_CAMERA")
local ROT_ORDER_ZYX = 2

local active = false
local cam_handle: number? = nil
local show_hud = true
local hide_player_in_freecam = false

local cam_x, cam_y, cam_z = 0.0, 0.0, 0.0
local vel_x, vel_y, vel_z = 0.0, 0.0, 0.0
local pitch, roll, yaw = 0.0, 0.0, 0.0
local fov = 55.0

local base_speed = 18.0
local boost_mult = 3.0
local look_speed = 85.0
local roll_speed = 60.0
local fov_speed = 35.0
local smoothing = 10.0

local pending_toggle = false
local pending_teleport = false
local pending_reset_view = false
local pending_restore = false
local status_notice = "Ready (F7)"
local key_down: { [number]: boolean } = {}

local function clamp(v: number, lo: number, hi: number): number
    if v < lo then
        return lo
    end
    if v > hi then
        return hi
    end
    return v
end

local function key_pressed(vk: number): boolean
    local down = vise.input.is_key_down(vk)
    local was_down = key_down[vk] == true
    key_down[vk] = down
    return down and not was_down
end

local function get_player_ped(): string?
    local ok, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
    if not ok or not vise.native.handle_valid(ped) then
        return nil
    end
    return ped
end

local function basis_from_euler(rx_deg: number, rz_deg: number): (number, number, number, number, number, number)
    local rx = math.rad(rx_deg)
    local rz = math.rad(rz_deg)
    local cos_x = math.cos(rx)
    local sin_x = math.sin(rx)
    local cos_z = math.cos(rz)
    local sin_z = math.sin(rz)

    -- RAGE world axes: +Y is north (yaw = 0), +X is east, +Z is up.
    local fx = -sin_z * cos_x
    local fy = cos_z * cos_x
    local fz = sin_x

    local rx_v = cos_z
    local ry_v = sin_z
    local rz_v = 0.0
    return fx, fy, fz, rx_v, ry_v, rz_v
end

local function destroy_freecam(reason: string)
    if cam_handle ~= nil then
        local cam = cam_handle
        pcall(vise.native.call, "CAMERA::RENDER_SCRIPT_CAMS", "b,b,i32,b,b,i32->", false, true, 250, true, false, 0)
        local ok_ex, exists = pcall(vise.native.call, "CAMERA::DOES_CAM_EXIST", "i32->b", cam)
        if ok_ex and exists then
            pcall(vise.native.call, "CAMERA::SET_CAM_ACTIVE", "i32,b->", cam, false)
            pcall(vise.native.call, "CAMERA::DESTROY_CAM", "i32,b->", cam, false)
        end
        cam_handle = nil
    end

    pcall(vise.native.call, "STREAMING::CLEAR_FOCUS", "->")

    local ped = get_player_ped()
    if ped then
        pcall(vise.native.call, "ENTITY::FREEZE_ENTITY_POSITION", "h,b->", ped, false)
        pcall(vise.native.call, "ENTITY::SET_ENTITY_VISIBLE", "h,b->", ped, true)
    end

    active = false
    vel_x, vel_y, vel_z = 0.0, 0.0, 0.0
    status_notice = reason
    vise.log("freecam: OFF (" .. reason .. ")")
end

local function enable_freecam()
    local ped = get_player_ped()
    if not ped then
        status_notice = "Player ped unavailable"
        vise.log("freecam: cannot enable (invalid player ped)")
        return
    end

    local ok_c, gx, gy, gz = pcall(vise.native.call, "CAMERA::GET_GAMEPLAY_CAM_COORD", "->v3")
    if ok_c then
        cam_x, cam_y, cam_z = gx, gy, gz
    else
        local ok_p, px, py, pz = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", ped, true)
        if not ok_p then
            status_notice = "Coords unavailable"
            return
        end
        cam_x, cam_y, cam_z = px, py, pz + 1.5
    end

    -- GTA VI 1.0.2.1 CAMERA::GET_GAMEPLAY_CAM_ROT returns Euler angles in RADIANS.
    local ok_r, rx, ry, rz = pcall(vise.native.call, "CAMERA::GET_GAMEPLAY_CAM_ROT", "i32->v3", ROT_ORDER_ZYX)
    if ok_r then
        pitch, roll, yaw = clamp(math.deg(rx), -89.0, 89.0), math.deg(ry), math.deg(rz)
    else
        pitch, roll, yaw = 0.0, 0.0, 0.0
    end

    local ok_f, gfov = pcall(vise.native.call, "CAMERA::GET_GAMEPLAY_CAM_FOV", "->f32")
    fov = if ok_f and gfov >= 15.0 and gfov <= 120.0 then gfov else 55.0

    local ok_cam, cam = pcall(
        vise.native.call,
        "CAMERA::CREATE_CAMERA_WITH_PARAMS",
        "u32,v3,v3,f32,b,i32->i32",
        DEFAULT_CAM_HASH,
        cam_x,
        cam_y,
        cam_z,
        math.rad(pitch),
        math.rad(roll),
        math.rad(yaw),
        fov,
        true,
        ROT_ORDER_ZYX
    )
    if not ok_cam or cam == 0 then
        status_notice = "Camera create failed"
        vise.log("freecam: CREATE_CAMERA_WITH_PARAMS failed (" .. tostring(cam) .. ")")
        return
    end

    cam_handle = cam
    pcall(vise.native.call, "CAMERA::SET_CAM_ACTIVE", "i32,b->", cam, true)
    pcall(vise.native.call, "CAMERA::RENDER_SCRIPT_CAMS", "b,b,i32,b,b,i32->", true, true, 250, true, false, 0)
    pcall(vise.native.call, "ENTITY::FREEZE_ENTITY_POSITION", "h,b->", ped, true)
    if hide_player_in_freecam then
        pcall(vise.native.call, "ENTITY::SET_ENTITY_VISIBLE", "h,b->", ped, false)
    end

    active = true
    vel_x, vel_y, vel_z = 0.0, 0.0, 0.0
    status_notice = "Active"
    vise.log(string.format("freecam: ON at (%.1f, %.1f, %.1f)", cam_x, cam_y, cam_z))
end

local function teleport_player_to_cam()
    if not active then
        return
    end
    local ped = get_player_ped()
    if not ped then
        destroy_freecam("ped lost")
        return
    end

    local target = ped
    local ok_v, veh = pcall(vise.native.call, "PED::GET_VEHICLE_PED_IS_USING", "h,b->h", ped, false)
    if ok_v and vise.native.handle_valid(veh) then
        target = veh
    end

    pcall(vise.native.call, "STREAMING::REQUEST_COLLISION_AT_COORD", "v3->", cam_x, cam_y, cam_z)
    local ok_tp, tp_err = pcall(
        vise.native.call,
        "ENTITY::SET_ENTITY_COORDS_NO_OFFSET",
        "h,v3,b,b,b,f32->",
        target,
        cam_x,
        cam_y,
        cam_z,
        false,
        false,
        false,
        0.0
    )
    if ok_tp then
        pcall(vise.native.call, "ENTITY::SET_ENTITY_HEADING", "h,f32->", target, math.rad(yaw))
        destroy_freecam("teleported")
        vise.log(string.format("freecam: teleported to (%.1f, %.1f, %.1f)", cam_x, cam_y, cam_z))
    else
        status_notice = "Teleport failed"
        vise.log("freecam: teleport failed (" .. tostring(tp_err) .. ")")
    end
end

vise.events.on("vise.mods.restore_all", function()
    pending_restore = true
end)

if not vise.native.available() then
    status_notice = "Offline (natives unavailable)"
    vise.log("freecam: loaded in offline mode (natives unavailable)")
else
    vise.log("freecam: ready (press F7 to toggle cinematic camera)")
end

vise.on_tick(function(dt: number)
    if not vise.native.available() then
        if pending_restore then
            pending_restore = false
            active = false
            cam_handle = nil
            vel_x, vel_y, vel_z = 0.0, 0.0, 0.0
            status_notice = "Restored"
        end
        return
    end

    if pending_restore then
        pending_restore = false
        pending_toggle = false
        pending_teleport = false
        pending_reset_view = false
        destroy_freecam("restore_all")
        return
    end

    local step_dt = clamp(if dt > 0.0 then dt else (1.0 / 60.0), 0.001, 0.1)

    if key_pressed(VK_F7) or pending_toggle then
        pending_toggle = false
        if active then
            destroy_freecam("toggled off")
        else
            enable_freecam()
        end
        return
    end

    if not active or cam_handle == nil then
        return
    end

    local ped = get_player_ped()
    if not ped then
        destroy_freecam("player unavailable")
        return
    end

    local ok_ex, cam_exists = pcall(vise.native.call, "CAMERA::DOES_CAM_EXIST", "i32->b", cam_handle)
    if not ok_ex or not cam_exists then
        cam_handle = nil
        destroy_freecam("camera released by game")
        return
    end

    if key_pressed(VK_T) or pending_teleport then
        pending_teleport = false
        teleport_player_to_cam()
        return
    end

    if key_pressed(VK_R) or pending_reset_view then
        pending_reset_view = false
        roll = 0.0
        fov = 55.0
        status_notice = "View reset"
    end

    -- Look controls (Arrow keys)
    if vise.input.is_key_down(VK_UP) then
        pitch = clamp(pitch + look_speed * step_dt, -89.0, 89.0)
    end
    if vise.input.is_key_down(VK_DOWN) then
        pitch = clamp(pitch - look_speed * step_dt, -89.0, 89.0)
    end
    if vise.input.is_key_down(VK_LEFT) then
        yaw = (yaw + look_speed * step_dt) % 360.0
    end
    if vise.input.is_key_down(VK_RIGHT) then
        yaw = (yaw - look_speed * step_dt) % 360.0
    end

    -- Q/E roll control, or Alt + Q/E to tune flight speed
    local alt_held = vise.input.is_key_down(VK_MENU)
    if alt_held then
        if vise.input.is_key_down(VK_Q) then
            base_speed = clamp(base_speed - 24.0 * step_dt, 2.0, 120.0)
        end
        if vise.input.is_key_down(VK_E) then
            base_speed = clamp(base_speed + 24.0 * step_dt, 2.0, 120.0)
        end
    else
        if vise.input.is_key_down(VK_Q) then
            roll = clamp(roll - roll_speed * step_dt, -85.0, 85.0)
        end
        if vise.input.is_key_down(VK_E) then
            roll = clamp(roll + roll_speed * step_dt, -85.0, 85.0)
        end
    end

    -- Z/C FOV zoom
    if vise.input.is_key_down(VK_Z) then
        fov = clamp(fov - fov_speed * step_dt, 15.0, 115.0)
    end
    if vise.input.is_key_down(VK_C) then
        fov = clamp(fov + fov_speed * step_dt, 15.0, 115.0)
    end

    -- 6-DoF movement with smooth exponential damping
    local fx, fy, fz, rx, ry, rz = basis_from_euler(pitch, yaw)
    local move_f = 0.0
    local move_r = 0.0
    local move_u = 0.0

    if vise.input.is_key_down(VK_W) then
        move_f += 1.0
    end
    if vise.input.is_key_down(VK_S) then
        move_f -= 1.0
    end
    if vise.input.is_key_down(VK_D) then
        move_r += 1.0
    end
    if vise.input.is_key_down(VK_A) then
        move_r -= 1.0
    end
    if vise.input.is_key_down(VK_SPACE) then
        move_u += 1.0
    end
    if vise.input.is_key_down(VK_CONTROL) then
        move_u -= 1.0
    end

    local speed = base_speed
    if vise.input.is_key_down(VK_SHIFT) then
        speed *= boost_mult
    end

    local target_vx = (fx * move_f + rx * move_r) * speed
    local target_vy = (fy * move_f + ry * move_r) * speed
    local target_vz = (fz * move_f + rz * move_r + move_u) * speed

    local alpha = clamp(1.0 - math.exp(-smoothing * step_dt), 0.0, 1.0)
    vel_x += (target_vx - vel_x) * alpha
    vel_y += (target_vy - vel_y) * alpha
    vel_z += (target_vz - vel_z) * alpha

    cam_x += vel_x * step_dt
    cam_y += vel_y * step_dt
    cam_z += vel_z * step_dt

    local cam = cam_handle :: number
    pcall(vise.native.call, "CAMERA::SET_CAM_COORD", "i32,v3,b->", cam, cam_x, cam_y, cam_z, false)
    pcall(
        vise.native.call,
        "CAMERA::SET_CAM_ROT",
        "i32,v3,i32,b->",
        cam,
        math.rad(pitch),
        math.rad(roll),
        math.rad(yaw),
        ROT_ORDER_ZYX,
        false
    )
    pcall(vise.native.call, "CAMERA::SET_CAM_FOV", "i32,f32->", cam, fov)
    pcall(vise.native.call, "STREAMING::SET_FOCUS_POS_AND_VEL", "v3,v3->", cam_x, cam_y, cam_z, vel_x, vel_y, vel_z)
end)

vise.ui.on_menu(function()
    vise.ui.push_color("title_bg", 0.08, 0.19, 0.28, 0.96)
    vise.ui.push_color("border", 0.24, 0.80, 0.95, 0.85)
    vise.ui.push_color("button", 0.12, 0.30, 0.44, 0.92)
    vise.ui.push_color("button_hover", 0.20, 0.62, 0.82, 0.96)

    vise.ui.window("Cinematic Freecam", function()
        vise.ui.text("State: " .. (if active then "ACTIVE" else "IDLE") .. " (" .. status_notice .. ")")
        vise.ui.text(string.format("Pos: %.1f, %.1f, %.1f", cam_x, cam_y, cam_z))
        vise.ui.text(string.format("Rot: P %.1f | R %.1f | Y %.1f | FOV %.1f", pitch, roll, yaw, fov))
        vise.ui.separator()

        if vise.ui.button(if active then "Exit Freecam (F7)" else "Enter Freecam (F7)") then
            pending_toggle = true
        end
        vise.ui.same_line()
        if vise.ui.button("Teleport Here (T)") then
            pending_teleport = true
        end
        vise.ui.same_line()
        if vise.ui.button("Reset View (R)") then
            pending_reset_view = true
        end

        base_speed = vise.ui.slider_float("Flight Speed (m/s)", base_speed, 2.0, 120.0)
        boost_mult = vise.ui.slider_float("Shift Boost", boost_mult, 1.5, 6.0)
        smoothing = vise.ui.slider_float("Damping", smoothing, 2.0, 20.0)
        fov = vise.ui.slider_float("Camera FOV", fov, 15.0, 115.0)
        show_hud = vise.ui.checkbox("Show Freecam HUD", show_hud)
        hide_player_in_freecam = vise.ui.checkbox("Hide Player Ped", hide_player_in_freecam)
    end, {
        x = 52,
        y = 52,
        w = 360,
        h = 270,
        bg = { 0.05, 0.09, 0.14, 0.92 },
    })

    vise.ui.pop_color(4)
end)

vise.ui.on_hud(function()
    if not show_hud or not active then
        return
    end

    local x = 24
    local y = 112
    local w = 310
    local h = 88

    vise.ui.draw_rect(x, y, w, h, 0.04, 0.08, 0.13, 0.84, 8.0)
    vise.ui.draw_rect(x, y, 4, h, 0.24, 0.84, 0.98, 0.96, 2.0)
    vise.ui.draw_line(x + 12, y + 26, x + w - 12, y + 26, 0.24, 0.84, 0.98, 0.45, 1.0)

    vise.ui.draw_text(
        x + 14,
        y + 7,
        string.format("FREECAM  |  %.0f m/s  |  FOV %.0f", base_speed, fov),
        0.48,
        0.92,
        1.00,
        1.0
    )
    vise.ui.draw_text(
        x + 14,
        y + 33,
        string.format("XYZ %.1f, %.1f, %.1f   ROLL %.0f", cam_x, cam_y, cam_z, roll),
        0.92,
        0.96,
        1.00,
        1.0
    )
    vise.ui.draw_text(
        x + 14,
        y + 53,
        "WASD/Space/Ctrl Fly | Arrows Look | Q/E Roll",
        0.68,
        0.82,
        0.92,
        0.95
    )
    vise.ui.draw_text(
        x + 14,
        y + 69,
        "Shift Boost | Alt+Q/E Speed | T Warp | F7 Exit",
        0.68,
        0.82,
        0.92,
        0.95
    )
end)
