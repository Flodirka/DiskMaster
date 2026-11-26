import { createContext, useContext } from 'react';

export const Language = createContext('en');

export function useLocale() {
  const language = useContext(Language);
  const locale = language === 'ru' ? 'ru-RU' : 'en-US';
  const tr = (en, ru) => language === 'ru' ? ru : en;
  return {
    language, locale, tr,
    number: (value, options) => new Intl.NumberFormat(locale, options).format(value),
    date: (value, options) => value ? new Date(value).toLocaleString(locale, options) : '—'
  };
}

const kinds = {
  'Аудио': 'Audio', 'Видео': 'Video', 'Изображения': 'Images', 'Документы': 'Documents', 'Архивы': 'Archives',
  'Исполняемые файлы': 'Executables', 'Игры': 'Games', 'Программы': 'Applications', 'Системные': 'System',
  'Прочее': 'Other', 'Папка': 'Folder', 'Файл': 'File', 'Облако': 'Cloud', 'Диск': 'Drive'
};

export const fileKind = (kind, language) => language === 'ru' ? kind : kinds[kind] ?? kind;
