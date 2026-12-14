--!strict
-- Native Game UI phone example (vise.gameui.phone.*): wallpaper and one app
-- on the home grid.
--
-- Both calls are safe to make before the phone is open:
--  * wallpaper_set keeps the picture key and rewrites home+0x50 at each open.
--  * app_add tracks the app and draws it inside the phone's next grid fill.
-- A closed phone answers UNAVAILABLE, so this example retries; the core keeps
-- the request either way. The offline/no-bridge path logs the reason once.

local WALLPAPER = "0xC58E8A5D46542B25" -- phone_home_background_01 -- vise-validate: ignore
local APP_NAME = "vise_demo"
local APP_LABEL = "VISE"
local RETRY_SECONDS = 20.0

local said_offline = false
local app_id: number? = nil
local next_try = 0.0

local function say(text: string)
    vise.log("phone example: " .. text)
end

local function retry(name: string, fn: () -> any)
    local ok, err = fn()
    if ok then
        say(name .. " ok")
        return true
    end
    say(name .. " not yet: " .. tostring(err))
    return false
end

vise.on_tick(function(dt: number)
    if type(vise.gameui) ~= "table" then
        if not said_offline then
            said_offline = true
            say("vise.gameui is not available in this host")
        end
        return
    end
    if not vise.gameui.available() then
        if not said_offline then
            said_offline = true
            say(tostring(vise.gameui.status()))
        end
        return
    end

    next_try -= dt
    if next_try > 0.0 and app_id ~= nil then
        return
    end
    next_try = RETRY_SECONDS

    retry("wallpaper", function()
        return vise.gameui.phone.wallpaper_set(WALLPAPER)
    end)

    if app_id == nil then
        local key, reason = vise.gameui.picture_load("examples/ui_kit_examples/icon_pin.png")
        if type(key) ~= "string" then
            say("app icon unavailable: " .. tostring(reason))
            return
        end
        local id, err = vise.gameui.phone.app_add(APP_NAME, APP_LABEL, key)
        if type(id) == "number" then
            app_id = id
            say("app tracked as " .. tostring(id) .. "; it draws at the next phone open")
        else
            say("app queued for the next open: " .. tostring(err))
        end
    end
end)
