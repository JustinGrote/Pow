vim.lsp.enable('powershell_lsp')

vim.api.nvim_buf_create_user_command(0, 'PowerShellLspTerminal', function()
  require('powershell_lsp.terminal').open()
end, { desc = 'Open the trusted PowerShell LSP shared terminal' })

vim.api.nvim_buf_create_user_command(0, 'PowerShellLspAttach', function()
  require('powershell_lsp.terminal').attach()
end, { desc = 'Attach nvim-dap to the PowerShell LSP shared terminal' })
