-- example/content/lua_interop/lua/plain_utils.lua
-- 场景 ②：完全无任何 ---@ 注解的老旧原生 Lua 模块，EraScript 编译器自动推导字段与函数返回类型！

local M = {}

M.JOIN_SEP = " | "

function M.round_int(v)
    return v - (v % 1)
end

function M.join_two(a, b)
    return a .. M.JOIN_SEP .. b
end

return M
