const STORAGE_KEY = 'wtsynth_lang';

const planCard = document.querySelector('#plan-card');

if (planCard) {
  const description = document.querySelector('#mode-description');
  const modeButtons = planCard.querySelectorAll('button[data-mode]');

  for (const button of modeButtons) {
    button.addEventListener('click', () => {
      planCard.dataset.mode = button.dataset.mode;
      if (button.dataset.description) {
        description.textContent = button.dataset.description;
      }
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
    const copiedText = button.dataset.copiedText || 'Copied.';
    const errorText = button.dataset.copyErrorText || 'Clipboard access failed.';
    button.hidden = false;

    button.addEventListener('click', async () => {
      try {
        await navigator.clipboard.writeText(command.textContent);
        status.textContent = copiedText;
      } catch {
        status.textContent = errorText;
      }
    });
  }
}

const langSwitchers = document.querySelectorAll('.lang-switcher');

if (langSwitchers.length) {
  for (const switcher of langSwitchers) {
    const summary = switcher.querySelector('summary');

    switcher.addEventListener('keydown', (event) => {
      if (event.key === 'Escape' && switcher.open) {
        switcher.open = false;
        if (summary) {
          summary.focus();
        }
      }
    });

    for (const link of switcher.querySelectorAll('a[data-lang]')) {
      link.addEventListener('click', (event) => {
        try {
          localStorage.setItem(STORAGE_KEY, link.dataset.lang);
        } catch {}

        if (
          window.location.hash &&
          !link.hash &&
          event.button === 0 &&
          !event.metaKey &&
          !event.ctrlKey &&
          !event.shiftKey &&
          !event.altKey
        ) {
          event.preventDefault();
          window.location.assign(link.href + window.location.hash);
        }
      });
    }
  }

  document.addEventListener('click', (event) => {
    for (const switcher of langSwitchers) {
      if (switcher.open && !switcher.contains(event.target)) {
        switcher.open = false;
      }
    }
  });
}
