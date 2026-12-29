local M = {}

function M.setup_dap()
  local dap = require('dap')
  if dap.adapters['pow'] then
    return
  end
  dap.adapters['pow'] = {
    type = 'executable',
    command = vim.env.POW_SERVER or 'pow',
    args = { 'dap' },
  }
  dap.configurations.ps1 = dap.configurations.ps1 or {}
  table.insert(dap.configurations.ps1, {
    type = 'pow',
    request = 'launch',
    name = 'Debug PowerShell script',
    script = '${file}',
  })
end

return M
