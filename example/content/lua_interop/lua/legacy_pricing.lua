-- example/content/lua_interop/lua/legacy_pricing.lua
-- 场景 ①：既有原生 Lua 库（附带标准 EmmyLua / LuaLS 注解），零标准库依赖，供 .ers 直接 import 并获静态类型校验

---@class LegacyPricing
local M = {}

---@type number
M.TAX_RATE = 0.1

---@param subtotal number
---@param rate number
---@return number
function M.calc_discount(subtotal, rate)
    local factor = 1.0 - rate
    if factor < 0.1 then
        factor = 0.1
    end
    return subtotal * factor
end

---@param prefix string
---@param tier string
---@return string
function M.format_tag(prefix, tier)
    return prefix .. "[" .. tier .. "]"
end

return M
