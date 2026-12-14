--!strict
-- Native Game UI bridge example (vise.gameui).
--
-- Posts one HUD notice and one prompt from the script thread, polls the
-- prompt once per tick, then hides it. A surface that is not implemented yet
-- returns false plus a reason, so every call is checked.

local notice_id: number? = nil
local prompt_id: number? = nil
local started = false

local function start()
    started = true
    if type(vise.gameui) ~= "table" then
        vise.log("vise.gameui is not available in this host")
        return
    end
    if not vise.gameui.available() then
        vise.log("game ui: " .. tostring(vise.gameui.status()))
        return
    end

    local id, why = vise.gameui.notice("tip", "", "VISE game UI bridge is up", nil, 5)
    if type(id) == "number" then
        notice_id = id
        vise.log("game ui: notice queued, id " .. tostring(id))
    else
        vise.log("game ui: notice refused: " .. tostring(why))
    end

    local pid, perr = vise.gameui.prompt("VISE PROMPT")
    if type(pid) == "number" then
        prompt_id = pid
        vise.log("game ui: prompt shown, id " .. tostring(pid))
    else
        vise.log("game ui: prompt refused: " .. tostring(perr))
    end
end

vise.on_tick(function(_dt)
    if not started then
        start()
        return
    end
    if prompt_id == nil then
        return
    end
    local pressed, err = vise.gameui.prompt_pressed(prompt_id)
    if pressed then
        vise.log("game ui: prompt pressed")
        local ok, hide_err = vise.gameui.prompt_hide(prompt_id)
        if not ok then
            vise.log("game ui: prompt hide refused: " .. tostring(hide_err))
        end
        prompt_id = nil
        if notice_id ~= nil then
            vise.gameui.cancel(notice_id)
            notice_id = nil
        end
    elseif pressed == false and err ~= nil then
        vise.log("game ui: prompt poll failed: " .. tostring(err))
        prompt_id = nil
    end
end)

vise.on_unload(function(reason: string)
    if reason == "shutdown" or type(vise.gameui) ~= "table" then
        return
    end
    if prompt_id ~= nil then
        pcall(vise.gameui.prompt_hide, prompt_id)
        prompt_id = nil
    end
    if notice_id ~= nil then
        pcall(vise.gameui.cancel, notice_id)
        notice_id = nil
    end
end)
