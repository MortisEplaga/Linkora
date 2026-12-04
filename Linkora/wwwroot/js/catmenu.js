const ROOT_CATEGORY_ID = 3711;
let allCategories = [];
let categoriesById = new Map();
let categorySearchIndex = [];
let categoryMenuMode = 'navigate';
let categoryMenuCallback = null;
let categorySearchActiveIndex = -1;
let tooltipTimer = null;
let tooltipElement = null;
let activeItem = null;

function getIcon(nameEn) {
    return Icons.getCategoryIcon(nameEn);
}

function normalizeCategorySearch(value) {
    return String(value || '')
        .normalize('NFD')
        .replace(/[\u0300-\u036f]/g, '')
        .toLowerCase()
        .replace(/ё/g, 'е')
        .trim();
}

function getCategoryName(category) {
    return category?.name || category?.nameEn || category?.nameLv || category?.nameRu || '';
}

function buildCategorySearchIndex() {
    categoriesById = new Map(allCategories.map(category => [Number(category.id), category]));
    categorySearchIndex = allCategories.map(category => {
        const names = [...new Set([
            category.name,
            category.nameEn,
            category.nameLv,
            category.nameRu
        ].filter(Boolean).map(String))];

        return {
            category,
            normalizedNames: names.map(normalizeCategorySearch)
        };
    });
}

async function loadAllCategories() {
    if (allCategories.length) return;

    const response = await fetch('/Category/All');
    if (!response.ok) throw new Error(`Failed to load categories (${response.status})`);

    const data = await response.json();
    allCategories = Array.isArray(data) ? data : [];
    buildCategorySearchIndex();
}

function updateColumnsVisibility() {
    const container = document.getElementById('catMenuColumns');
    const menu = document.getElementById('catMenu');
    if (!container || !menu) return;

    const columns = Array.from(container.children);
    const availableWidth = window.innerWidth;
    const colWidth = 240;
    let totalWidth = 0;

    for (let i = columns.length - 1; i >= 0; i--) {
        totalWidth += colWidth;
        if (totalWidth > availableWidth && i < columns.length - 1) columns[i].classList.add('catmenu-col-hidden');
        else columns[i].classList.remove('catmenu-col-hidden');
    }

    const visibleCount = columns.filter(c => !c.classList.contains('catmenu-col-hidden')).length;
    menu.style.width = Math.min(visibleCount * colWidth, availableWidth) + 'px';
}

window.addEventListener('resize', updateColumnsVisibility);

function hideCategorySearchResults() {
    const input = document.getElementById('catMenuSearch');
    const results = document.getElementById('catMenuSearchResults');
    if (results) {
        results.classList.remove('catmenu-search-results-open');
        results.replaceChildren();
    }
    if (input) {
        input.setAttribute('aria-expanded', 'false');
        input.removeAttribute('aria-activedescendant');
    }
    categorySearchActiveIndex = -1;
}

function clearCategorySearch(keepFocus = false) {
    const input = document.getElementById('catMenuSearch');
    const clearButton = document.getElementById('catMenuSearchClear');
    if (input) input.value = '';
    if (clearButton) clearButton.hidden = true;
    hideCategorySearchResults();
    if (keepFocus) input?.focus();
}

function showCategorySearchResults() {
    const results = document.getElementById('catMenuSearchResults');
    const input = document.getElementById('catMenuSearch');
    if (!results || !input) return;
    results.classList.add('catmenu-search-results-open');
    input.setAttribute('aria-expanded', 'true');
}

function getCategoryPath(category) {
    const path = [];
    let current = category;
    let depth = 0;

    while (current && Number(current.id) !== ROOT_CATEGORY_ID && depth < 50) {
        path.unshift(getCategoryName(current));
        current = categoriesById.get(Number(current.parentId));
        depth++;
    }

    return path.join(' › ');
}

function setActiveCategorySearchResult(index) {
    const input = document.getElementById('catMenuSearch');
    const options = [...document.querySelectorAll('#catMenuSearchResults [role="option"]')];
    if (!input || !options.length) return;

    categorySearchActiveIndex = (index + options.length) % options.length;
    options.forEach((option, optionIndex) => {
        const isActive = optionIndex === categorySearchActiveIndex;
        option.classList.toggle('catmenu-search-result-active', isActive);
        option.setAttribute('aria-selected', String(isActive));
    });

    const activeOption = options[categorySearchActiveIndex];
    input.setAttribute('aria-activedescendant', activeOption.id);
    activeOption.scrollIntoView({ block: 'nearest' });
}

function selectCategory(category) {
    if (!category) return;

    if (categoryMenuMode === 'navigate') {
        window.location.href = `/Category/Index/${encodeURIComponent(category.id)}`;
    } else if (categoryMenuMode === 'select' && typeof categoryMenuCallback === 'function') {
        categoryMenuCallback({ id: category.id, name: getCategoryName(category) });
    }

    closeCatMenu();
}

function renderCategorySearchResults() {
    const input = document.getElementById('catMenuSearch');
    const clearButton = document.getElementById('catMenuSearchClear');
    const results = document.getElementById('catMenuSearchResults');
    if (!input || !results) return;

    const query = normalizeCategorySearch(input.value);
    if (clearButton) clearButton.hidden = !input.value.trim();
    categorySearchActiveIndex = -1;
    input.removeAttribute('aria-activedescendant');

    if (!query) {
        hideCategorySearchResults();
        return;
    }

    const terms = query.split(/\s+/).filter(Boolean);
    const matches = categorySearchIndex
        .map(entry => {
            const matchedNames = entry.normalizedNames.filter(name => terms.every(term => name.includes(term)));
            if (!matchedNames.length) return null;

            const displayName = normalizeCategorySearch(getCategoryName(entry.category));
            const score = matchedNames.some(name => name.startsWith(query))
                ? 0
                : (displayName.startsWith(terms[0]) ? 1 : 2);
            return { category: entry.category, score };
        })
        .filter(Boolean)
        .sort((a, b) => a.score - b.score || getCategoryName(a.category).localeCompare(getCategoryName(b.category)))
        .slice(0, 10);

    results.replaceChildren();

    if (!matches.length) {
        const empty = document.createElement('div');
        empty.className = 'catmenu-search-empty';
        empty.setAttribute('role', 'status');
        empty.textContent = translate('catmenu_search_no_results');
        results.appendChild(empty);
        showCategorySearchResults();
        return;
    }

    matches.forEach(({ category }, index) => {
        const option = document.createElement('button');
        option.type = 'button';
        option.id = `catMenuSearchOption-${category.id}`;
        option.className = 'catmenu-search-result';
        option.dataset.categoryId = category.id;
        option.setAttribute('role', 'option');
        option.setAttribute('aria-selected', 'false');
        option.tabIndex = -1;

        const name = document.createElement('span');
        name.className = 'catmenu-search-result-name';
        name.textContent = getCategoryName(category);
        option.appendChild(name);

        const pathText = getCategoryPath(category);
        if (pathText && pathText !== getCategoryName(category)) {
            const path = document.createElement('span');
            path.className = 'catmenu-search-result-path';
            path.textContent = pathText;
            option.appendChild(path);
        }

        option.addEventListener('mouseenter', () => setActiveCategorySearchResult(index));
        option.addEventListener('click', () => selectCategory(category));
        results.appendChild(option);
    });

    showCategorySearchResults();
}

function handleCategorySearchKeydown(event) {
    const results = document.getElementById('catMenuSearchResults');
    const options = [...document.querySelectorAll('#catMenuSearchResults [role="option"]')];
    const resultsOpen = results?.classList.contains('catmenu-search-results-open');

    if (event.key === 'ArrowDown' && resultsOpen && options.length) {
        event.preventDefault();
        setActiveCategorySearchResult(categorySearchActiveIndex + 1);
    } else if (event.key === 'ArrowUp' && resultsOpen && options.length) {
        event.preventDefault();
        setActiveCategorySearchResult(categorySearchActiveIndex < 0 ? options.length - 1 : categorySearchActiveIndex - 1);
    } else if (event.key === 'Enter' && resultsOpen && options.length) {
        event.preventDefault();
        const index = categorySearchActiveIndex < 0 ? 0 : categorySearchActiveIndex;
        const category = categoriesById.get(Number(options[index].dataset.categoryId));
        selectCategory(category);
    } else if (event.key === 'Escape' && resultsOpen) {
        event.preventDefault();
        hideCategorySearchResults();
    }
}

function openCatMenu(mode = 'navigate', callback = null) {
    categoryMenuMode = mode;
    categoryMenuCallback = callback;
    clearCategorySearch();

    loadAllCategories()
        .then(() => {
            renderCol(0, ROOT_CATEGORY_ID);
            showMenu();
        })
        .catch(error => console.error('Could not load category menu', error));
}

function showMenu() {
    document.getElementById('catMenu')?.classList.add('catmenu-open');
    document.getElementById('catMenuOverlay')?.classList.add('catmenu-overlay-open');
    setTimeout(updateColumnsVisibility, 50);
}

function closeCatMenu() {
    document.getElementById('catMenu')?.classList.remove('catmenu-open');
    document.getElementById('catMenuOverlay')?.classList.remove('catmenu-overlay-open');
    clearCategorySearch();
    clearTimeout(tooltipTimer);
    removeTooltip();
    activeItem = null;
}

function renderCol(colIndex, parentId) {
    const container = document.getElementById('catMenuColumns');
    if (!container) return;

    while (container.children.length > colIndex)
        container.removeChild(container.lastChild);

    const items = allCategories.filter(c => Number(c.parentId) === Number(parentId));
    if (!items.length) {
        updateColumnsVisibility();
        return;
    }

    const isTopLevel = (Number(parentId) === ROOT_CATEGORY_ID);
    const col = document.createElement('div');
    col.className = 'catmenu-col';

    if (colIndex > 0) {
        const backItem = document.createElement('div');
        backItem.className = 'catmenu-item catmenu-back-row';

        const backLink = document.createElement('a');
        backLink.className = 'catmenu-link';
        backLink.href = 'javascript:void(0)';

        const backIcon = document.createElement('span');
        backIcon.className = 'catmenu-icon';
        backIcon.innerHTML = `<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m12 19-7-7 7-7"/><path d="M19 12H5"/></svg>`;

        const backLabel = document.createElement('span');
        backLabel.className = 'catmenu-label';
        backLabel.textContent = translate('catmenu_back');
        backLink.appendChild(backIcon);
        backLink.appendChild(backLabel);
        backItem.appendChild(backLink);

        backItem.addEventListener('click', (event) => {
            event.stopPropagation();
            clearCategorySearch();
            clearTimeout(tooltipTimer);
            removeTooltip();
            activeItem = null;
            container.removeChild(col);
            updateColumnsVisibility();
        });

        col.appendChild(backItem);
    }

    items.forEach(item => {
        const hasChildren = allCategories.some(c => Number(c.parentId) === Number(item.id));
        const icon = isTopLevel ? getIcon(item.nameEn || item.name) : null;

        const el = document.createElement('div');
        el.className = 'catmenu-item';

        const link = document.createElement('a');
        link.className = 'catmenu-link';
        link.href = 'javascript:void(0)';

        if (icon) {
            const iconSpan = document.createElement('span');
            iconSpan.className = 'catmenu-icon';
            iconSpan.innerHTML = icon;
            link.appendChild(iconSpan);
        }

        const labelSpan = document.createElement('span');
        labelSpan.className = 'catmenu-label';
        labelSpan.textContent = getCategoryName(item);
        link.appendChild(labelSpan);

        el.appendChild(link);

        if (hasChildren) {
            const arrowSpan = document.createElement('span');
            arrowSpan.className = 'catmenu-arrow';
            arrowSpan.textContent = '›';
            el.appendChild(arrowSpan);
        }

        el.addEventListener('click', function (event) {
            event.stopPropagation();
            clearCategorySearch();

            const isAlreadyActive = el.classList.contains('catmenu-item-active');

            if (isAlreadyActive) {
                clearTimeout(tooltipTimer);
                removeTooltip();

                if (categoryMenuMode === 'navigate') {
                    window.location.href = '/Category/Index/' + item.id;
                    closeCatMenu();
                } else if (categoryMenuMode === 'select') {
                    if (typeof categoryMenuCallback === 'function')
                        categoryMenuCallback({ id: item.id, name: getCategoryName(item) });
                    closeCatMenu();
                }
                return;
            }

            col.querySelectorAll('.catmenu-item').forEach(i => i.classList.remove('catmenu-item-active'));
            el.classList.add('catmenu-item-active');
            activeItem = el;

            clearTimeout(tooltipTimer);
            removeTooltip();

            tooltipTimer = setTimeout(() => {
                if (activeItem === el && el.classList.contains('catmenu-item-active')) {
                    showTooltip(el, translate('catmenu_confirm_hint'));
                }
            }, 1000);

            if (hasChildren) {
                renderCol(colIndex + 1, item.id);
            } else {
                while (container.children.length > colIndex + 1)
                    container.removeChild(container.lastChild);
                updateColumnsVisibility();
            }
        });
        col.appendChild(el);
    });

    container.appendChild(col);
    updateColumnsVisibility();
}

const categorySearchInput = document.getElementById('catMenuSearch');
const categorySearchClearButton = document.getElementById('catMenuSearchClear');
categorySearchInput?.setAttribute('aria-label', translate('catmenu_search_label'));
categorySearchClearButton?.setAttribute('aria-label', translate('catmenu_search_clear'));
categorySearchInput?.addEventListener('input', renderCategorySearchResults);
categorySearchInput?.addEventListener('keydown', handleCategorySearchKeydown);
categorySearchClearButton?.addEventListener('click', () => clearCategorySearch(true));

document.getElementById('catMenuColumns')?.addEventListener('mouseenter', function (event) {
    const item = event.target.closest('.catmenu-item');
    if (!item) return;

    if (activeItem && item !== activeItem) {
        clearTimeout(tooltipTimer);
        removeTooltip();
        activeItem = null;
    }
}, true);

function showTooltip(element, text) {
    removeTooltip();

    const rect = element.getBoundingClientRect();
    tooltipElement = document.createElement('div');
    tooltipElement.className = 'catmenu-tooltip';
    tooltipElement.textContent = text;
    tooltipElement.style.left = (rect.left + rect.width / 2) + 'px';
    tooltipElement.style.top = (rect.bottom + 8) + 'px';
    document.body.appendChild(tooltipElement);
}

function removeTooltip() {
    if (tooltipElement) {
        tooltipElement.remove();
        tooltipElement = null;
    }
}

document.addEventListener('DOMContentLoaded', () => {
    const catBtn = document.getElementById('categoriesBtn');
    if (catBtn) {
        catBtn.addEventListener('click', () => openCatMenu('navigate', null));
    }
});
