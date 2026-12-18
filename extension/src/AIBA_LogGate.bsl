// The way in over an external connection. This module runs in the CLIENT process; the files are on the
// server, so it only forwards to the server module.

Функция Журналы(Имена) Экспорт
	Возврат AIBA_LogFiles.Журналы(Имена);
КонецФункции

Функция Размеры(Список) Экспорт
	Возврат AIBA_LogFiles.Размеры(Список);
КонецФункции

Функция Сегменты(Гуид) Экспорт
	Возврат AIBA_LogFiles.Сегменты(Гуид);
КонецФункции

Функция Прочитать(Гуид, ИмяФайла, Смещение, Максимум) Экспорт
	Возврат AIBA_LogFiles.Прочитать(Гуид, ИмяФайла, Смещение, Максимум);
КонецФункции
