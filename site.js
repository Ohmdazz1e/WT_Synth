const strategyDescription = {
  smaller: '优先复用匹配的本地文件，补丁包提供其余所需文件。',
  compat: '优先复用匹配的模型和贴图，其余文件优先从补丁包提取。',
  absolute: '使用全量独立包时，所需文件都可从补丁包提取。',
};

const planCard = document.querySelector('#plan-card');

if (planCard) {
  const description = document.querySelector('#mode-description');
  const modeButtons = planCard.querySelectorAll('button[data-mode]');

  for (const button of modeButtons) {
    button.addEventListener('click', () => {
      const selectedMode = button.dataset.mode;
      planCard.dataset.mode = selectedMode;
      description.textContent = strategyDescription[selectedMode];
      for (const option of modeButtons) {
        option.setAttribute('aria-pressed', String(option === button));
      }
    });
  }
}

if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
  for (const button of document.querySelectorAll('[data-copy-command]')) {
    const command = document.getElementById(button.dataset.copyCommand);
    const status = button.closest('.code-card').querySelector('.copy-status');
    button.hidden = false;

    button.addEventListener('click', async () => {
      try {
        await navigator.clipboard.writeText(command.textContent);
        status.textContent = '已复制。';
      } catch {
        status.textContent = '无法访问剪贴板，请选中文本复制。';
      }
    });
  }
}
