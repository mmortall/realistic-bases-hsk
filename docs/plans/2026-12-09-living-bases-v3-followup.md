# Follow-up план: Living HSK Fortress v3 (референсы, святилища, библиотеки, энергетика и логистика)

Зафиксировано 2026-12-09 для следующей итерации улучшений генератора баз (`RealisticBases` + HSK 1.7).

---

## 1. Референсные изображения

### Загруженные в сессию (ключевые разборы)
- Горная мега-база (общая планировка кварталов, обороны, дворов и логистики):
  [media_1796820561242_1d441c2c.jpg](file:///C:/Users/Sergey%20Taraban/.gemini/antigravity/brain/d56bed2f-b380-45a1-9b5c-1b857590b280/.user_uploaded/media_1796820561242_1d441c2c.jpg)
- Атомный энергоблок (`Rimatomics_SK`: реактор, бассейн выдержки, паровая турбина, трансформатор, консоль, водяные охладители на воде + резервная генераторная `Rimefeller_SK` / DBH):
  [media_1796821297061_24d73234.jpg](file:///C:/Users/Sergey%20Taraban/.gemini/antigravity/brain/d56bed2f-b380-45a1-9b5c-1b857590b280/.user_uploaded/media_1796821297061_24d73234.jpg)
- Библиотека / читальный зал (`Bookcase`, диваны/кресла, книги `TextBook` / `Schematic` / `Tome`):
  [media_1796821891886_6fe89329.jpg](file:///C:/Users/Sergey%20Taraban/.gemini/antigravity/brain/d56bed2f-b380-45a1-9b5c-1b857590b280/.user_uploaded/media_1796821891886_6fe89329.jpg)

### Папка референсов пользователя (`C:\Downloads\rim_world`)
- [2.png](file:///C:/Downloads/rim_world/2.png)
- [3.png](file:///C:/Downloads/rim_world/3.png)
- [image.png](file:///C:/Downloads/rim_world/image.png)
- [output.jpg](file:///C:/Downloads/rim_world/output.jpg)
- [RimWorldWin64_WELe7l7HAX.png.webp](file:///C:/Downloads/rim_world/RimWorldWin64_WELe7l7HAX.png.webp)
- [Rim_Base.jpg](file:///C:/Downloads/rim_world/Rim_Base.jpg)
- [Screenshot_2026-04-06_044850.png](file:///C:/Downloads/rim_world/Screenshot_2026-04-06_044850.png)

---

## 2. Идеи и фичи на реализацию (v3)

### 2.1. Святилища / Храмы под религию фракции (`Ideology` / `Royalty`)
- Для поселений с активной идеологией (`ModsConfig.IdeologyActive` и `faction.ideos?.PrimaryIdeo != null`) выделять отдельную комнату-святилище (или тронный зал для `Empire` / `Ultra`).
- Брать реальные культовые постройки из `PrimaryIdeo.PreceptsListForReading` (`Precept_Building`):
  - Главный алтарь (`Altar_Small`, `Altar_Medium`, `Altar_Large`) или идеограмма (`Ideogram`),
  - Кафедра (`Lectern`), скамьи / молитвенные коврики (`Pew`, `KneelSheet`, `KneelPillow`), колонны (`Column`),
  - Напольные плиты/ковры и светильники/жаровни (включая `Darklight` / `DarklightBrazier`, если религия предпочитает тёмный свет), стилизованные через `ideo.GetStyleFor(...)`.

### 2.2. Библиотека / Читальный зал (живой интерьер + ценный лут)
- На `Medieval+` / `Industrial+` / `Spacer+` базах добавлять библиотеку (или книжный уголок в комнате отдыха / лаборатории):
  - Книжные шкафы (`Bookcase` / `BookcaseSmall`), заполненные книгами (`TextBook`, `Schematic`, `Novel`, а на `Anomaly`-совместимых базах — редкие `Tome`),
  - Комфортные кресла/диваны и настольные/настенные лампы,
  - При размещении рядом с исследовательскими столами — естественный бонус к скорости исследований и высокоценный трофей для игрока после штурма.

### 2.3. Тяжёлая энергетика (`Rimatomics_SK` / `Rimatomics_SK++` / `Rimefeller_SK`)
- Оба мода присутствуют в стандартной сборке HSK (`Rimatomics_SK`, `Rimatomics_SK++`, `Rimefeller_SK`).
- На крупных `Spacer` / `Ultra` базах (опционально по доступности дефов через `DefDatabase.GetNamedSilentFail`):
  - Атомный энергоблок: реактор (`Type A` / исследовательский), паровая турбина, трансформатор, консоль управления, бассейн выдержки топлива;
  - Если рядом с базой есть водоём — ставить водяные охладители на берегу (`Water Cooler`), иначе — градирню;
  - Резервная генераторная на дизельных/химтопливных генераторах и баках `Rimefeller_SK` / `Core_SK`.

### 2.4. Логистика, транспорт и животноводство
- **Батарея транспортных капсул (`TransportPod`):** на крупных `Industrial+` / `Spacer` / `Ultra` базах — открытая площадка с 3–6 пусковыми установками (`PodLauncher` + `TransportPod`) для реалистичной логистики и возможного бегства/подкреплений.
- **Посадочная площадка шаттла (`Shuttle`):** на `Ultra` / имперских базах — размеченная площадка во внутреннем дворе (ванильный/Royalty `Shuttle` без сторонних зависимостей).
- **Хлев / загон для животных:** на `Medieval` / `Industrial` базах — огороженный загон с кормушками рядом с кухней/морозильником.
- **Примечание по сторонним модам:** наземный транспорт (*Vehicle Framework* / *Vanilla Vehicles Expanded*) и *SRTS Expanded* не входят в стандартный HSK — если когда-либо добавлять поддержку, то строго опционально через `DefDatabase.GetNamedSilentFail`.

### 2.5. Квартальная планировка (из референсной горной базы)
- Чёткое зонирование: внешний оборонительный вал -> общественный/жилой квартал (модули по 4 отдельные спальни, столовая, медпункт) -> производственно-складской цех со стеллажами -> изолированный тюремный блок -> энергоблок и логистика.
