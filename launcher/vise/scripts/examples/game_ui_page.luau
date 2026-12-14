--!strict
-- Native Game UI alert page example (vise.gameui.page).
--
-- Press F8 to open the page; F8 again closes it. A/B presses come back through
-- page_poll and close it too. The heading and button labels go through the
-- bridge's text hook; the body is a literal string. On a host without the page
-- path the call returns false and a reason. This example never opens on load.

local heading = "VISE PAGE"
local body = "This page is drawn by the title's own alert screen. A and B are the title's buttons."
local buttons = { "OK", "BACK" }

local handle: string? = nil
local elapsed = 0.0

local function close_page()
    if handle == nil then
        return
    end
    local closed, err = vise.gameui.page_close(handle)
    if not closed then
        vise.log("game ui: page close failed: " .. tostring(err))
    end
    handle = nil
    elapsed = 0.0
end

local function open_page()
    if type(vise.gameui) ~= "table" then
        vise.log("vise.gameui is not available in this host")
        return
    end
    if not vise.gameui.available() then
        vise.log("game ui: " .. tostring(vise.gameui.status()))
        return
    end
    local opened, why = vise.gameui.page(heading, body, buttons, 0, 6)
    if type(opened) == "string" then
        handle = opened
        elapsed = 0.0
        vise.log("game ui: page opened, handle " .. opened)
    else
        vise.log("game ui: page refused: " .. tostring(why))
    end
end

vise.on_tick(function(dt)
    if vise.input.just_pressed("F8") then
        if handle ~= nil then
            close_page()
        else
            open_page()
        end
    end

    if handle == nil then
        return
    end
    elapsed += dt
    local slot, err = vise.gameui.page_poll(handle)
    if type(slot) == "number" and slot > 0 then
        vise.log("game ui: page button " .. tostring(slot) .. " pressed")
        close_page()
    elseif slot == false then
        -- The page is not tracked any more (for example after a script reload);
        -- try to take it down anyway so it cannot stay up unanswered.
        vise.log("game ui: page poll failed: " .. tostring(err))
        close_page()
    elseif elapsed > 15.0 then
        close_page()
    end
end)

vise.on_unload(function(reason: string)
    if reason ~= "shutdown" then
        close_page()
    end
end)
