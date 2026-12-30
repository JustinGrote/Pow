local function run()
  vim.opt.runtimepath:prepend(vim.fn.getcwd() .. '/editors/neovim')
  vim.cmd('filetype plugin on')
  assert(#vim.lsp.get_clients({ name = 'powershell_lsp' }) == 0, 'PowerShell started without a script')

  vim.cmd('enew')
  vim.api.nvim_buf_set_name(0, vim.fn.tempname() .. '.ps1')
  vim.api.nvim_buf_set_lines(0, 0, -1, false, { 'function Before {' })
  vim.cmd('setfiletype ps1')
  local buf = vim.api.nvim_get_current_buf()
  local client
  assert(vim.wait(10000, function()
    client = vim.lsp.get_clients({ bufnr = buf, name = 'powershell_lsp' })[1]
    return client and client.initialized
  end), 'PowerShell server did not attach')

  assert(vim.wait(10000, function()
    return #vim.diagnostic.get(buf) > 0
  end), 'No parser diagnostic reached Neovim')
  vim.api.nvim_buf_set_lines(buf, 0, -1, false, { 'function After {', '}', "'é😀'; After" })
  assert(vim.wait(10000, function()
    return #vim.diagnostic.get(buf) == 0
  end), 'Parser diagnostic did not clear after edit')

  local document = { textDocument = vim.lsp.util.make_text_document_params(buf) }
  local symbols = assert(client:request_sync('textDocument/documentSymbol', document, 10000, buf))
  assert(not symbols.err and symbols.result[1].name == 'After', vim.inspect(symbols))
  local folds = assert(client:request_sync('textDocument/foldingRange', document, 10000, buf))
  assert(not folds.err and folds.result[1].endLine == 1, vim.inspect(folds))
  local lenses = assert(client:request_sync('textDocument/codeLens', document, 10000, buf))
  assert(not lenses.err and #lenses.result == 1, vim.inspect(lenses))
  local preferences = client.capabilities.general and client.capabilities.general.positionEncodings
  assert(client.offset_encoding == (preferences and preferences[1] or 'utf-16'), client.offset_encoding)
  assert(lenses.result[1].command == nil, vim.inspect(lenses))
  local resolved = assert(client:request_sync('codeLens/resolve', lenses.result[1], 10000, buf))
  assert(not resolved.err and resolved.result.command.title == '1 reference', vim.inspect(resolved))
  local jump = assert(client:request_sync('workspace/executeCommand', resolved.result.command, 10000, buf))
  assert(not jump.err and vim.deep_equal(vim.api.nvim_win_get_cursor(0), { 3, #"'é😀'; " }), vim.inspect(jump))
end

local ok, failure = xpcall(run, debug.traceback)
if not ok then
  io.stderr:write(failure .. '\n')
  vim.cmd('cquit')
end
vim.cmd('qa!')
